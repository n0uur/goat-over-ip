using System;
using System.Collections.Generic;
using System.IO;

namespace GoatOverIP.Core.Net
{
    /// <summary>First byte of every StructureBuilt (host to client) and StructureBuildRequest (client to host) packet.</summary>
    public enum StructureMessage : byte
    {
        Records = 1,
        Moves = 2,
        Verdict = 3,
        Work = 4,
        WorkResult = 5,
        Progress = 6,
        Manifest = 7,
        RecordRequest = 8
    }

    [Flags]
    public enum StructureRecordFlags : byte
    {
        None = 0,
        Animate = 1,
        Particles = 2,
        /// <summary>The object is part of the location's scene. Each machine has its own copy and only the record is shared.</summary>
        SceneObject = 4,
        /// <summary>The builder paid for it and gets the materials back when it is refused.</summary>
        Paid = 8
    }

    [Flags]
    public enum StructureRemovalFlags : byte
    {
        None = 0,
        /// <summary>A player tore the building down, as opposed to it being used up, upgraded or cleaned away.</summary>
        Demolished = 1,
        /// <summary>The record stays behind marked as destroyed, so that the scene does not create the object again.</summary>
        KeepRecord = 2
    }

    public enum StructureVerdict : byte
    {
        Accepted = 0,
        /// <summary>The host already has this record. Nothing to do.</summary>
        Duplicate = 1,
        /// <summary>It was built and removed again in the meantime.</summary>
        Gone = 2,
        /// <summary>Something else stands there.</summary>
        Blocked = 3,
        /// <summary>The host has the same thing under another ID, which the client takes over.</summary>
        Twin = 4,
        Invalid = 5
    }

    public enum StructureWorkAction : byte
    {
        Hit = 1,
        /// <summary>Id is the farm plot: crops are not saved and have a different ID on each machine.</summary>
        HitCrop = 2,
        CancelBuildSite = 3,
        /// <summary>The last hit on rubble in the Woolhaven shrine room, which only marks its record as destroyed.</summary>
        BreakShrineRubble = 4
    }

    public enum StructureWorkOutcome : byte
    {
        Progress = 0,
        /// <summary>This hit completed the work, so this player gets the result.</summary>
        Finished = 1,
        /// <summary>Someone else completed or removed it first.</summary>
        Gone = 2,
        /// <summary>The host has no such object. The client carries on alone.</summary>
        Unknown = 3
    }

    /// <summary>
    /// Names a structure on both machines. Saved structures share their ID. Everything else, like the trees of a
    /// dungeon room, is created by each machine itself and is found by type and position.
    /// </summary>
    public struct StructureRef
    {
        public int Location;
        public int Id;
        public int Type;
        public bool Saved;
        public float X;
        public float Y;

        public void WriteTo(NetWriter w)
        {
            w.WriteInt32(Location);
            w.WriteInt32(Id);
            w.WriteInt32(Type);
            w.WriteBool(Saved);
            w.WriteSingle(X);
            w.WriteSingle(Y);
        }

        public static StructureRef ReadFrom(NetReader r) => new StructureRef
        {
            Location = r.ReadInt32(),
            Id = r.ReadInt32(),
            Type = r.ReadInt32(),
            Saved = r.ReadBool(),
            X = StructurePacket.ReadFinite(r),
            Y = StructurePacket.ReadFinite(r)
        };
    }

    public struct StructureRecord
    {
        public const int None = -1;

        public StructureRecordFlags Flags;
        /// <summary>The building this one upgrades, or None. It disappears in the same step.</summary>
        public int ReplacesId;
        public byte[] Data;

        public bool Has(StructureRecordFlags flag) => (Flags & flag) != 0;

        public void WriteTo(NetWriter w)
        {
            w.WriteByte((byte)Flags);
            w.WriteInt32(ReplacesId);
            w.WriteBytes(Data);
        }

        public static StructureRecord ReadFrom(NetReader r)
        {
            var record = new StructureRecord { Flags = (StructureRecordFlags)r.ReadByte(), ReplacesId = r.ReadInt32(), Data = r.ReadBytes() };
            if (record.Data.Length == 0) throw new InvalidDataException("Empty structure record");
            return record;
        }
    }

    public struct StructureMove
    {
        public int Id;
        public float X;
        public float Y;
        public float Z;
        public int GridX;
        public int GridY;
        public int Direction;
        public int Rotation;

        public void WriteTo(NetWriter w)
        {
            w.WriteInt32(Id);
            w.WriteSingle(X);
            w.WriteSingle(Y);
            w.WriteSingle(Z);
            w.WriteInt32(GridX);
            w.WriteInt32(GridY);
            w.WriteInt32(Direction);
            w.WriteInt32(Rotation);
        }

        public static StructureMove ReadFrom(NetReader r) => new StructureMove
        {
            Id = r.ReadInt32(),
            X = StructurePacket.ReadFinite(r),
            Y = StructurePacket.ReadFinite(r),
            Z = StructurePacket.ReadFinite(r),
            GridX = r.ReadInt32(),
            GridY = r.ReadInt32(),
            Direction = r.ReadInt32(),
            Rotation = r.ReadInt32()
        };
    }

    public struct StructureRemoval
    {
        public StructureRef Target;
        public StructureRemovalFlags Flags;

        public bool Has(StructureRemovalFlags flag) => (Flags & flag) != 0;

        public void WriteTo(NetWriter w)
        {
            Target.WriteTo(w);
            w.WriteByte((byte)Flags);
        }

        public static StructureRemoval ReadFrom(NetReader r) => new StructureRemoval { Target = StructureRef.ReadFrom(r), Flags = (StructureRemovalFlags)r.ReadByte() };
    }

    public struct StructureJudgement
    {
        public int Id;
        public StructureVerdict Verdict;
        /// <summary>Set when the verdict is Twin.</summary>
        public int HostId;
        public byte[] HostData;

        public void WriteTo(NetWriter w)
        {
            w.WriteInt32(Id);
            w.WriteByte((byte)Verdict);
            if (Verdict != StructureVerdict.Twin) return;
            w.WriteInt32(HostId);
            w.WriteBytes(HostData);
        }

        public static StructureJudgement ReadFrom(NetReader r)
        {
            var result = new StructureJudgement { Id = r.ReadInt32(), Verdict = (StructureVerdict)r.ReadByte() };
            if (result.Verdict > StructureVerdict.Invalid) throw new InvalidDataException("Unknown structure verdict");
            if (result.Verdict != StructureVerdict.Twin) return result;
            result.HostId = r.ReadInt32();
            result.HostData = r.ReadBytes();
            return result;
        }
    }

    public struct StructureWork
    {
        /// <summary>No tool in the game does more than a fraction of this in one swing.</summary>
        public const float MaxAmount = 100f;

        public int Sequence;
        public StructureWorkAction Action;
        public StructureRef Target;
        public float Amount;

        public void WriteTo(NetWriter w)
        {
            w.WriteInt32(Sequence);
            w.WriteByte((byte)Action);
            Target.WriteTo(w);
            w.WriteSingle(Amount);
        }

        public static StructureWork ReadFrom(NetReader r)
        {
            var work = new StructureWork
            {
                Sequence = r.ReadInt32(),
                Action = (StructureWorkAction)r.ReadByte(),
                Target = StructureRef.ReadFrom(r),
                Amount = StructurePacket.ReadFinite(r)
            };
            if (work.Action < StructureWorkAction.Hit || work.Action > StructureWorkAction.BreakShrineRubble)
                throw new InvalidDataException("Unknown structure work");
            if (work.Amount < 0f || work.Amount > MaxAmount) throw new InvalidDataException($"Impossible work amount {work.Amount}");
            return work;
        }
    }

    public struct StructureWorkResult
    {
        public int Sequence;
        public StructureWorkOutcome Outcome;
        public float Progress;

        public void WriteTo(NetWriter w)
        {
            w.WriteInt32(Sequence);
            w.WriteByte((byte)Outcome);
            w.WriteSingle(Progress);
        }

        public static StructureWorkResult ReadFrom(NetReader r)
        {
            var result = new StructureWorkResult { Sequence = r.ReadInt32(), Outcome = (StructureWorkOutcome)r.ReadByte(), Progress = StructurePacket.ReadFinite(r) };
            if (result.Outcome > StructureWorkOutcome.Unknown) throw new InvalidDataException("Unknown work outcome");
            return result;
        }
    }

    /// <summary>Progress of something that has no saved record. Saved records carry theirs through the cult state.</summary>
    public struct StructureProgress
    {
        public StructureRef Target;
        public bool Crop;
        public float Progress;

        public void WriteTo(NetWriter w)
        {
            Target.WriteTo(w);
            w.WriteBool(Crop);
            w.WriteSingle(Progress);
        }

        public static StructureProgress ReadFrom(NetReader r) =>
            new StructureProgress { Target = StructureRef.ReadFrom(r), Crop = r.ReadBool(), Progress = StructurePacket.ReadFinite(r) };
    }

    /// <summary>What the host has standing at one location, to repair differences after joining or on request.</summary>
    public struct StructureManifestEntry
    {
        public int Id;
        public int Type;
        public float X;
        public float Y;
        public int Rotation;
        public int Direction;
        /// <summary>Kept as a destroyed record, see StructureRemovalFlags.KeepRecord.</summary>
        public bool Broken;

        public bool Matches(in StructureManifestEntry other) =>
            Type == other.Type && Broken == other.Broken &&
            Math.Abs(X - other.X) < 0.05f && Math.Abs(Y - other.Y) < 0.05f && Rotation == other.Rotation && Direction == other.Direction;

        public void WriteTo(NetWriter w)
        {
            w.WriteInt32(Id);
            w.WriteInt32(Type);
            w.WriteSingle(X);
            w.WriteSingle(Y);
            w.WriteInt32(Rotation);
            w.WriteInt32(Direction);
            w.WriteBool(Broken);
        }

        public static StructureManifestEntry ReadFrom(NetReader r) => new StructureManifestEntry
        {
            Id = r.ReadInt32(),
            Type = r.ReadInt32(),
            X = StructurePacket.ReadFinite(r),
            Y = StructurePacket.ReadFinite(r),
            Rotation = r.ReadInt32(),
            Direction = r.ReadInt32(),
            Broken = r.ReadBool()
        };
    }

    public static class StructurePacket
    {
        /// <summary>Entries per packet. A new day in a large cult changes far fewer.</summary>
        public const int MaxEntries = 256;
        /// <summary>The game stops growing weeds at 120 and a full base holds well under a thousand records.</summary>
        public const int MaxManifest = 16384;

        public static bool IsForRole(StructureMessage message, bool host)
        {
            switch (message)
            {
                case StructureMessage.Records:
                case StructureMessage.Moves:
                    return true;
                case StructureMessage.Work:
                case StructureMessage.RecordRequest:
                    return host;
                default:
                    return !host;
            }
        }

        public static NetWriter Begin(bool host, StructureMessage message)
        {
            var w = new NetWriter(host ? PacketType.StructureBuilt : PacketType.StructureBuildRequest);
            w.WriteByte((byte)message);
            return w;
        }

        public static StructureMessage ReadMessage(NetReader r, bool host)
        {
            var message = (StructureMessage)r.ReadByte();
            if (message < StructureMessage.Records || message > StructureMessage.RecordRequest || !IsForRole(message, host))
                throw new InvalidDataException($"Unexpected structure message {message}");
            return message;
        }

        public static void WriteRecords(NetWriter w, IReadOnlyList<StructureRecord> records)
        {
            w.WriteUInt16((ushort)records.Count);
            foreach (StructureRecord record in records) record.WriteTo(w);
        }

        public static StructureRecord[] ReadRecords(NetReader r)
        {
            var records = new StructureRecord[ReadCount(r, r.ReadUInt16(), MaxEntries, 9)];
            for (int i = 0; i < records.Length; i++) records[i] = StructureRecord.ReadFrom(r);
            return records;
        }

        public static void WriteMoves(NetWriter w, IReadOnlyList<StructureMove> moves)
        {
            w.WriteUInt16((ushort)moves.Count);
            foreach (StructureMove move in moves) move.WriteTo(w);
        }

        public static StructureMove[] ReadMoves(NetReader r)
        {
            var moves = new StructureMove[ReadCount(r, r.ReadUInt16(), MaxEntries, 32)];
            for (int i = 0; i < moves.Length; i++) moves[i] = StructureMove.ReadFrom(r);
            return moves;
        }

        /// <summary>Removals are the whole content of StructureRemoved and StructureRemoveRequest.</summary>
        public static byte[] BuildRemovals(bool host, IReadOnlyList<StructureRemoval> removals)
        {
            var w = new NetWriter(host ? PacketType.StructureRemoved : PacketType.StructureRemoveRequest);
            w.WriteUInt16((ushort)removals.Count);
            foreach (StructureRemoval removal in removals) removal.WriteTo(w);
            return w.ToArray();
        }

        public static StructureRemoval[] ReadRemovals(NetReader r)
        {
            var removals = new StructureRemoval[ReadCount(r, r.ReadUInt16(), MaxEntries, 22)];
            for (int i = 0; i < removals.Length; i++) removals[i] = StructureRemoval.ReadFrom(r);
            return removals;
        }

        public static void WriteManifest(NetWriter w, int location, IReadOnlyList<StructureManifestEntry> entries)
        {
            w.WriteInt32(location);
            w.WriteInt32(entries.Count);
            foreach (StructureManifestEntry entry in entries) entry.WriteTo(w);
        }

        public static StructureManifestEntry[] ReadManifest(NetReader r, out int location)
        {
            location = r.ReadInt32();
            var entries = new StructureManifestEntry[ReadCount(r, r.ReadInt32(), MaxManifest, 25)];
            for (int i = 0; i < entries.Length; i++) entries[i] = StructureManifestEntry.ReadFrom(r);
            return entries;
        }

        public static void WriteRequest(NetWriter w, int location, IReadOnlyList<int> ids)
        {
            w.WriteInt32(location);
            w.WriteInt32(ids.Count);
            foreach (int id in ids) w.WriteInt32(id);
        }

        public static int[] ReadRequest(NetReader r, out int location)
        {
            location = r.ReadInt32();
            var ids = new int[ReadCount(r, r.ReadInt32(), MaxManifest, 4)];
            for (int i = 0; i < ids.Length; i++) ids[i] = r.ReadInt32();
            return ids;
        }

        // Checked before the array is allocated.
        private static int ReadCount(NetReader r, int count, int max, int entrySize)
        {
            if (count < 0 || count > max || (long)count * entrySize > r.Remaining) throw new InvalidDataException($"Impossible structure count {count}");
            return count;
        }

        internal static float ReadFinite(NetReader r)
        {
            float value = r.ReadSingle();
            if (float.IsNaN(value) || float.IsInfinity(value)) throw new InvalidDataException("Structure value is not a number");
            return value;
        }
    }
}
