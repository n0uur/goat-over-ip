using System.Collections.Generic;
using System.IO;

namespace GoatOverIP.Core.Net
{
    public enum StoryMessage : byte
    {
        Travel = 1,         // either -> partner: a story scene change began here, come along
        ChoiceOpen = 2,     // either -> partner: a native two-way choice is on screen (host also arbitrates it)
        ChoiceJoin = 3,     // client -> host: showing a mirrored copy of the choice
        ChoiceLine = 4,     // host -> client: the committed answer, or -1
        ChoicePick = 5,     // client -> host
        ChoiceClose = 6,    // either -> partner: my copy is gone
        ChoiceRelease = 7,  // host -> client: nobody arbitrates this choice (any more)
        Room = 8,           // either -> partner: a room-sized story scene replaced the dungeon room
        ResultsOpen = 9,    // either -> partner: the run is over, show the native results
        ResultsClose = 10   // either -> partner: results confirmed
    }

    // Story scenes that native code plays inside the dungeon scene after a run.
    public enum StoryRoom : byte { DeathCat = 1, MysticSeller = 2, Yngya = 3 }

    // One player's native scene change, with everything the other machine needs to arrive in the same place.
    public struct StoryTravel
    {
        private const int MaxQuotes = 16;

        public uint Id;
        public string FromScene, Scene, Title;
        public byte Transition, Effect;
        public float Duration;
        // GameManager.ToShip: the run is over and its temporary data is dropped.
        public bool EndsRun;
        // A new dungeon run: both machines must generate the same rooms.
        public bool StartsRun;
        public string RunName;
        public int RunLocation, Seed, Layer, PreviousLayer, EndlessLevel, ScenarioType, ScenarioIndex, ScenarioFleece;
        public bool UseAllLayers;
        public List<int> Quotes;

        public void Write(NetWriter w)
        {
            w.WriteUInt32(Id);
            w.WriteString(FromScene);
            w.WriteString(Scene);
            w.WriteString(Title);
            w.WriteByte(Transition);
            w.WriteByte(Effect);
            w.WriteSingle(Duration);
            w.WriteBool(EndsRun);
            w.WriteBool(StartsRun);
            if (StartsRun)
            {
                w.WriteString(RunName);
                w.WriteInt32(RunLocation);
                w.WriteInt32(Seed);
                w.WriteInt32(Layer);
                w.WriteInt32(PreviousLayer);
                w.WriteInt32(EndlessLevel);
                w.WriteInt32(ScenarioType);
                w.WriteInt32(ScenarioIndex);
                w.WriteInt32(ScenarioFleece);
                w.WriteBool(UseAllLayers);
            }
            w.WriteInt32(Quotes?.Count ?? 0);
            if (Quotes == null) return;
            foreach (int quote in Quotes) w.WriteInt32(quote);
        }

        public static StoryTravel Read(NetReader r)
        {
            StoryTravel travel = new StoryTravel
            {
                Id = r.ReadUInt32(),
                FromScene = r.ReadString(),
                Scene = r.ReadString(),
                Title = r.ReadString(),
                Transition = r.ReadByte(),
                Effect = r.ReadByte(),
                Duration = r.ReadSingle(),
                EndsRun = r.ReadBool(),
                StartsRun = r.ReadBool()
            };
            if (!(travel.Duration > 0f && travel.Duration <= 60f)) throw new InvalidDataException("Invalid travel duration.");
            if (travel.StartsRun)
            {
                travel.RunName = r.ReadString();
                travel.RunLocation = r.ReadInt32();
                travel.Seed = r.ReadInt32();
                travel.Layer = r.ReadInt32();
                travel.PreviousLayer = r.ReadInt32();
                travel.EndlessLevel = r.ReadInt32();
                travel.ScenarioType = r.ReadInt32();
                travel.ScenarioIndex = r.ReadInt32();
                travel.ScenarioFleece = r.ReadInt32();
                travel.UseAllLayers = r.ReadBool();
            }
            int quotes = r.ReadInt32();
            if (quotes < 0 || quotes > MaxQuotes) throw new InvalidDataException($"Invalid quote count: {quotes}");
            travel.Quotes = new List<int>(quotes);
            for (int i = 0; i < quotes; i++) travel.Quotes.Add(r.ReadInt32());
            return travel;
        }
    }

    // A native ChoiceIndicator. The script identifies and arbitrates it, the rest is its layout.
    public struct StoryChoice
    {
        public CutsceneScript Script;
        public string Subtitle1, Subtitle2, Prompt;
        public float X, Y, Z, OffsetX, OffsetY;

        public void Write(NetWriter w)
        {
            Script.Write(w);
            w.WriteString(Subtitle1);
            w.WriteString(Subtitle2);
            w.WriteString(Prompt);
            w.WriteSingle(X);
            w.WriteSingle(Y);
            w.WriteSingle(Z);
            w.WriteSingle(OffsetX);
            w.WriteSingle(OffsetY);
        }

        public static StoryChoice Read(NetReader r)
        {
            StoryChoice choice = new StoryChoice
            {
                Script = CutsceneScript.Read(r),
                Subtitle1 = r.ReadString(),
                Subtitle2 = r.ReadString(),
                Prompt = r.ReadString(),
                X = r.ReadSingle(),
                Y = r.ReadSingle(),
                Z = r.ReadSingle(),
                OffsetX = r.ReadSingle(),
                OffsetY = r.ReadSingle()
            };
            if (choice.Script.Responses.Count != 2) throw new InvalidDataException("A choice has two answers.");
            return choice;
        }
    }

    // ---------------- TEMPLE CEREMONIES (PacketType.TempleCeremonySync) ----------------

    public enum CeremonyMessage : byte
    {
        Perform = 1,   // client -> host: the client's player performs this ceremony, run it natively
        Denied = 2,    // host -> client
        Finished = 3,  // host -> client
        Menu = 4,      // host -> client: a native menu waits for the performer
        Answer = 5,    // client -> host
        Props = 6,     // runner -> partner: overlays, effects and lights of the temple
        Cast = 7,      // runner -> partner: followers taking part whose pose changed
        CastEnd = 8,   // runner -> partner: copies made for the ceremony are gone
        Sound = 9,     // runner -> partner
        Hold = 10,     // client -> host: complete list of followers a ceremony run by the client is using
        Altar = 11,    // whoever stands at the altar -> partner: its menu, for them to look at
        Sermon = 12,   // runner -> partner: the orbs, numbers and bar of a sermon
        Faith = 13,    // runner -> partner: the bar that shows what a ceremony did for the faith
        Lectern = 14,  // whoever stands at the altar -> partner: whether the book lies on it
        Effect = 15,   // runner -> partner: smoke, shakes, music and sounds that go on
        Thing = 16,    // runner -> partner: something the ritual has created
        Dress = 17     // runner -> partner: what a follower wears on the way out
    }

    public enum CeremonyKind : byte { Sermon = 1, Ritual = 2, Doctrine = 3, CrystalDoctrine = 4 }

    public enum CeremonyMenu : byte { Follower = 1, PlayerUpgrade = 2, SermonCategory = 3 }

    public struct CeremonyMenuRequest
    {
        private const int MaxOptions = 1024;

        public int Ceremony, Sequence, Type;
        public CeremonyMenu Menu;
        public bool Cancellable;
        // Option and native availability status.
        public List<KeyValuePair<int, int>> Options;

        public void Write(NetWriter w)
        {
            w.WriteInt32(Ceremony);
            w.WriteInt32(Sequence);
            w.WriteByte((byte)Menu);
            w.WriteInt32(Type);
            w.WriteBool(Cancellable);
            WriteOptions(w, Options);
        }

        public static void WriteOptions(NetWriter w, List<KeyValuePair<int, int>> options)
        {
            w.WriteInt32(options?.Count ?? 0);
            if (options == null) return;
            foreach (KeyValuePair<int, int> option in options)
            {
                w.WriteInt32(option.Key);
                w.WriteInt32(option.Value);
            }
        }

        public static List<KeyValuePair<int, int>> ReadOptions(NetReader r)
        {
            int count = r.ReadInt32();
            if (count < 0 || count > MaxOptions) throw new InvalidDataException($"Invalid ceremony menu size: {count}");
            var options = new List<KeyValuePair<int, int>>(count);
            for (int i = 0; i < count; i++) options.Add(new KeyValuePair<int, int>(r.ReadInt32(), r.ReadInt32()));
            return options;
        }

        public static CeremonyMenuRequest Read(NetReader r)
        {
            CeremonyMenuRequest request = new CeremonyMenuRequest
            {
                Ceremony = r.ReadInt32(),
                Sequence = r.ReadInt32(),
                Menu = (CeremonyMenu)r.ReadByte(),
                Type = r.ReadInt32(),
                Cancellable = r.ReadBool()
            };
            request.Options = ReadOptions(r);
            return request;
        }
    }

    // A follower in a ceremony. Copies are the temporary doubles native rituals spawn; Id then names the copy
    // and Source the follower it looks like.
    public struct CastPose
    {
        public int Id, Source;
        // Outside: a copy that dances in the camp instead of the temple.
        // Plain: without the bubbles, marks and bars that hang over a follower otherwise.
        public bool Copy, Loop, Hooded, Outside, Plain;
        public float X, Y, Z, Facing, ScaleX, Alpha;
        // What the body does, and the face.
        public string Animation, Face;
        // What the game was asked to dress them in. Empty: still the same.
        public byte[] Clothes;

        // Clothes are a new array whenever somebody is dressed.
        public bool SameAs(CastPose other) => Face == other.Face && Plain == other.Plain && ReferenceEquals(Clothes, other.Clothes) && Near(Alpha, other.Alpha, 0.02f) && Copy == other.Copy && Loop == other.Loop && Hooded == other.Hooded && Animation == other.Animation &&
            Near(X, other.X, 0.02f) && Near(Y, other.Y, 0.02f) && Near(Z, other.Z, 0.02f) &&
            Near(Facing, other.Facing, 2f) && Near(ScaleX, other.ScaleX, 0.01f);

        private static bool Near(float a, float b, float tolerance) => a - b < tolerance && b - a < tolerance;

        public void Write(NetWriter w)
        {
            w.WriteInt32(Id);
            w.WriteInt32(Source);
            w.WriteBool(Copy);
            w.WriteBool(Loop);
            w.WriteBool(Hooded);
            w.WriteBool(Outside);
            w.WriteBool(Plain);
            w.WriteSingle(X);
            w.WriteSingle(Y);
            w.WriteSingle(Z);
            w.WriteSingle(Facing);
            w.WriteSingle(ScaleX);
            w.WriteString(Animation);
            w.WriteString(Face);
            w.WriteBytes(Clothes);
            w.WriteSingle(Alpha);
        }

        public static CastPose Read(NetReader r) => new CastPose
        {
            Id = r.ReadInt32(),
            Source = r.ReadInt32(),
            Copy = r.ReadBool(),
            Loop = r.ReadBool(),
            Hooded = r.ReadBool(),
            Outside = r.ReadBool(),
            Plain = r.ReadBool(),
            X = r.ReadSingle(),
            Y = r.ReadSingle(),
            Z = r.ReadSingle(),
            Facing = r.ReadSingle(),
            ScaleX = r.ReadSingle(),
            Animation = r.ReadString(),
            Face = r.ReadString(),
            Clothes = r.ReadBytes(),
            Alpha = r.ReadSingle()
        };
    }

    public static class CeremonyLists
    {
        private const int Max = 1024;

        public static void WriteIds(NetWriter w, ICollection<int> ids)
        {
            w.WriteInt32(ids.Count);
            foreach (int id in ids) w.WriteInt32(id);
        }

        public static HashSet<int> ReadIds(NetReader r)
        {
            int count = Count(r);
            HashSet<int> ids = new HashSet<int>();
            for (int i = 0; i < count; i++) ids.Add(r.ReadInt32());
            return ids;
        }

        public static int Count(NetReader r)
        {
            int count = r.ReadInt32();
            if (count < 0 || count > Max) throw new InvalidDataException($"Invalid ceremony list length: {count}");
            return count;
        }
    }
}
