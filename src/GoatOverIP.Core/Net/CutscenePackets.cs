using System;
using System.Collections.Generic;
using System.IO;

namespace GoatOverIP.Core.Net
{
    public enum CutsceneMessage : byte
    {
        Trigger = 1,      // either -> partner: run this native entry point too
        Script = 2,       // either -> partner: a dialogue opened (host also arbitrates it)
        Join = 3,         // client -> host: showing a mirrored copy of a dialogue
        Line = 4,         // host -> client: authoritative line/answer
        Advance = 5,      // client -> host
        Answer = 6,       // client -> host
        Close = 7,        // either -> partner: my copy of a dialogue is gone
        Release = 8,      // host -> client: not arbitrated, advance it locally
        SkipRequest = 9,  // client -> host
        SkipCommit = 10,  // host -> client
        StageBegin = 11,  // either -> partner: native conversation camera/letterbox started
        StageView = 12,   // either -> partner, unreliable: camera, letterbox and skip prompt
        StageEnd = 13     // either -> partner
    }

    public readonly struct CutsceneScope : IEquatable<CutsceneScope>
    {
        public readonly int Location, RoomX, RoomY;

        public CutsceneScope(int location, int roomX, int roomY)
        {
            Location = location;
            RoomX = roomX;
            RoomY = roomY;
        }

        public bool Equals(CutsceneScope other) => Location == other.Location && RoomX == other.RoomX && RoomY == other.RoomY;
        public override bool Equals(object obj) => obj is CutsceneScope other && Equals(other);
        public override int GetHashCode() => (Location * 397 ^ RoomX) * 397 ^ RoomY;
        public override string ToString() => $"{Location}({RoomX},{RoomY})";

        public void Write(NetWriter w)
        {
            w.WriteInt32(Location);
            w.WriteInt32(RoomX);
            w.WriteInt32(RoomY);
        }

        public static CutsceneScope Read(NetReader r) => new CutsceneScope(r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
    }

    public enum CutsceneActor : byte { None, Lamb, Goat, Scene }

    // A native object named by hierarchy path. Procedural rooms can repeat a path, so position breaks ties.
    public struct CutsceneObjectRef
    {
        public CutsceneActor Kind;
        public string Path;
        public float X, Y, Z;

        public void Write(NetWriter w)
        {
            w.WriteByte((byte)Kind);
            if (Kind != CutsceneActor.Scene) return;
            w.WriteString(Path);
            w.WriteSingle(X);
            w.WriteSingle(Y);
            w.WriteSingle(Z);
        }

        public static CutsceneObjectRef Read(NetReader r)
        {
            CutsceneObjectRef value = new CutsceneObjectRef { Kind = (CutsceneActor)r.ReadByte() };
            if (value.Kind > CutsceneActor.Scene) throw new InvalidDataException("Unknown cutscene actor.");
            if (value.Kind != CutsceneActor.Scene) return value;
            value.Path = r.ReadString();
            value.X = r.ReadSingle();
            value.Y = r.ReadSingle();
            value.Z = r.ReadSingle();
            return value;
        }
    }

    public struct CutsceneTrigger
    {
        public CutsceneScope Scope;
        public string Component;
        public CutsceneObjectRef Target;
        public bool ActorIsLamb;
        public byte[] Recruit;

        public void Write(NetWriter w)
        {
            Scope.Write(w);
            w.WriteString(Component);
            Target.Write(w);
            w.WriteBool(ActorIsLamb);
            w.WriteBytes(Recruit);
        }

        public static CutsceneTrigger Read(NetReader r) => new CutsceneTrigger
        {
            Scope = CutsceneScope.Read(r),
            Component = r.ReadString(),
            Target = CutsceneObjectRef.Read(r),
            ActorIsLamb = r.ReadBool(),
            Recruit = r.ReadBytes()
        };
    }

    public struct CutsceneEntry
    {
        public string Term, Character, Animation, DefaultAnimation, Sound;
        public CutsceneObjectRef Speaker;
        public float OffsetX, OffsetY, OffsetZ, Zoom, Pitch, Vibrato;
        public bool Loop, SetZoom;
        public int FollowerId;

        public void Write(NetWriter w)
        {
            w.WriteString(Term);
            w.WriteString(Character);
            w.WriteString(Animation);
            w.WriteString(DefaultAnimation);
            w.WriteString(Sound);
            Speaker.Write(w);
            w.WriteSingle(OffsetX);
            w.WriteSingle(OffsetY);
            w.WriteSingle(OffsetZ);
            w.WriteSingle(Zoom);
            w.WriteSingle(Pitch);
            w.WriteSingle(Vibrato);
            w.WriteBool(Loop);
            w.WriteBool(SetZoom);
            w.WriteInt32(FollowerId);
        }

        public static CutsceneEntry Read(NetReader r) => new CutsceneEntry
        {
            Term = r.ReadString(),
            Character = r.ReadString(),
            Animation = r.ReadString(),
            DefaultAnimation = r.ReadString(),
            Sound = r.ReadString(),
            Speaker = CutsceneObjectRef.Read(r),
            OffsetX = r.ReadSingle(),
            OffsetY = r.ReadSingle(),
            OffsetZ = r.ReadSingle(),
            Zoom = r.ReadSingle(),
            Pitch = r.ReadSingle(),
            Vibrato = r.ReadSingle(),
            Loop = r.ReadBool(),
            SetZoom = r.ReadBool(),
            FollowerId = r.ReadInt32()
        };
    }

    // One card of a native doctrine choice.
    public struct CutsceneDoctrine
    {
        public int Category, Level;
        public bool First;
    }

    // Everything the partner needs to show a dialogue whose native source only runs on the sender.
    public sealed class CutsceneScript
    {
        private const int MaxEntries = 128;
        private const int MaxResponses = 16;

        public CutsceneScope Scope;
        public ulong Key;
        public int Position;
        // The last line waits for a native choice (dialogue wheel or doctrine cards) instead of a button press.
        public bool EndsInChoice;
        // Whose head the dialogue box shows.
        public bool GoatLeads;
        public List<CutsceneEntry> Entries = new List<CutsceneEntry>();
        public List<string> Responses = new List<string>();
        public List<CutsceneDoctrine> Doctrines = new List<CutsceneDoctrine>();

        public int ChoiceCount => Responses.Count > 0 ? Responses.Count : Doctrines.Count;

        public void Write(NetWriter w)
        {
            Scope.Write(w);
            w.WriteInt64(unchecked((long)Key));
            w.WriteInt32(Position);
            w.WriteBool(EndsInChoice);
            w.WriteBool(GoatLeads);
            w.WriteInt32(Entries.Count);
            foreach (CutsceneEntry entry in Entries) entry.Write(w);
            w.WriteInt32(Responses.Count);
            foreach (string term in Responses) w.WriteString(term);
            w.WriteInt32(Doctrines.Count);
            foreach (CutsceneDoctrine doctrine in Doctrines)
            {
                w.WriteInt32(doctrine.Category);
                w.WriteInt32(doctrine.Level);
                w.WriteBool(doctrine.First);
            }
        }

        public static CutsceneScript Read(NetReader r)
        {
            CutsceneScript script = new CutsceneScript
            {
                Scope = CutsceneScope.Read(r),
                Key = unchecked((ulong)r.ReadInt64()),
                Position = r.ReadInt32(),
                EndsInChoice = r.ReadBool(),
                GoatLeads = r.ReadBool()
            };
            int entries = Count(r, MaxEntries);
            if (entries == 0 || script.Position < 0 || script.Position > entries)
                throw new InvalidDataException("Invalid cutscene script.");
            for (int i = 0; i < entries; i++) script.Entries.Add(CutsceneEntry.Read(r));
            int responses = Count(r, MaxResponses);
            for (int i = 0; i < responses; i++) script.Responses.Add(r.ReadString());
            int doctrines = Count(r, MaxResponses);
            for (int i = 0; i < doctrines; i++)
                script.Doctrines.Add(new CutsceneDoctrine { Category = r.ReadInt32(), Level = r.ReadInt32(), First = r.ReadBool() });
            return script;
        }

        private static int Count(NetReader r, int max)
        {
            int count = r.ReadInt32();
            if (count < 0 || count > max) throw new InvalidDataException($"Invalid cutscene list length: {count}");
            return count;
        }
    }

    public struct CutsceneLine
    {
        public ulong Key;
        public uint Epoch;
        // Number of confirmed advances: the visible entry index, or the entry count once finished.
        public int Position;
        public int Answer;
        // The host runs the native source itself, so its world effects are the authoritative ones.
        public bool HostNative;

        public void Write(NetWriter w)
        {
            w.WriteInt64(unchecked((long)Key));
            w.WriteUInt32(Epoch);
            w.WriteInt32(Position);
            w.WriteInt32(Answer);
            w.WriteBool(HostNative);
        }

        public static CutsceneLine Read(NetReader r) => new CutsceneLine
        {
            Key = unchecked((ulong)r.ReadInt64()),
            Epoch = r.ReadUInt32(),
            Position = r.ReadInt32(),
            Answer = r.ReadInt32(),
            HostNative = r.ReadBool()
        };
    }

    public struct CutsceneView
    {
        public uint Stage, Sequence;
        public float X, Y, Z, Pitch, Yaw, Roll;
        public bool Letterbox, SkipPrompt;
        // Where native code put the partner's avatar on the sending machine, and what it plays there.
        public bool HasPose, PoseLoop;
        public float PoseX, PoseY, PoseZ, Facing, ScaleX;
        public string Animation;

        public void Write(NetWriter w)
        {
            w.WriteUInt32(Stage);
            w.WriteUInt32(Sequence);
            w.WriteSingle(X);
            w.WriteSingle(Y);
            w.WriteSingle(Z);
            w.WriteSingle(Pitch);
            w.WriteSingle(Yaw);
            w.WriteSingle(Roll);
            w.WriteBool(Letterbox);
            w.WriteBool(SkipPrompt);
            w.WriteBool(HasPose);
            if (!HasPose) return;
            w.WriteSingle(PoseX);
            w.WriteSingle(PoseY);
            w.WriteSingle(PoseZ);
            w.WriteSingle(Facing);
            w.WriteSingle(ScaleX);
            w.WriteBool(PoseLoop);
            w.WriteString(Animation);
        }

        public static CutsceneView Read(NetReader r)
        {
            CutsceneView view = new CutsceneView
            {
                Stage = r.ReadUInt32(),
                Sequence = r.ReadUInt32(),
                X = Finite(r),
                Y = Finite(r),
                Z = Finite(r),
                Pitch = Finite(r),
                Yaw = Finite(r),
                Roll = Finite(r)
            };
            view.Letterbox = r.ReadBool();
            view.SkipPrompt = r.ReadBool();
            view.HasPose = r.ReadBool();
            if (!view.HasPose) return view;
            view.PoseX = Finite(r);
            view.PoseY = Finite(r);
            view.PoseZ = Finite(r);
            view.Facing = Finite(r);
            view.ScaleX = Finite(r);
            view.PoseLoop = r.ReadBool();
            view.Animation = r.ReadString();
            return view;
        }

        private static float Finite(NetReader r)
        {
            float value = r.ReadSingle();
            if (float.IsNaN(value) || float.IsInfinity(value)) throw new InvalidDataException("Invalid cutscene camera.");
            return value;
        }
    }
}
