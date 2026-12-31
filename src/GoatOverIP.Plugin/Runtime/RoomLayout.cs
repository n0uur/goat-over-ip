using System;
using System.Collections;
using System.Collections.Generic;
using GoatOverIP.Core.Net;
using HarmonyLib;
using MMBiomeGeneration;
using MMRoomGeneration;
using UnityEngine;
using Random = UnityEngine.Random;

namespace GoatOverIP.Plugin.Runtime
{
    // Rooms are built on both machines from one seed, but native generation also draws from Unity's global
    // random numbers and in the order its assets happen to load. Here every such draw depends on the room alone.
    internal static class RoomLayout
    {
        private const int MaxRooms = 512, MaxEncounters = 4096;

        private static readonly AccessTools.FieldRef<GenerateRoom, System.Random> RoomRandom =
            AccessTools.FieldRefAccess<GenerateRoom, System.Random>("RandomSeed");

        // Encounters are not repeated within a run. A player who joins later needs to know what was used before each room.
        private static readonly Dictionary<int, List<string>> UsedBefore = new Dictionary<int, List<string>>();
        private static int _biomeSeed;
        private static int _drawing;

        internal static bool Active => Plugin.Runtime?.Session?.IsActive == true && BiomeGenerator.Instance != null;

        // Decorations load at different speeds and may draw numbers of their own when they appear.
        internal static bool IsDrawing => _drawing > 0;

        internal static IEnumerator Seeded(IEnumerator native, int seed) => Active ? new Draw(native, seed) : native;

        internal static int SeedOf(Component thing)
        {
            Vector3 at = thing.transform.position;
            unchecked
            {
                int hash = RoomOf(thing) * 486187739 + Mathf.RoundToInt(at.x * 20f);
                hash = hash * 486187739 + Mathf.RoundToInt(at.y * 20f);
                hash = hash * 486187739 + Mathf.RoundToInt(at.z * 20f);
                // Not the sibling index: that follows loading order.
                foreach (char c in thing.GetType().Name + thing.name + thing.transform.parent?.name) hash = hash * 31 + c;
                return hash;
            }
        }

        internal static int SeedOf(Component thing, string kind) => Hash(RoomOf(thing), kind);

        // Special rooms are created, and may already choose their props, while the floor loads. The current room is then still
        // that of the previous floor, or none for a player who just joined, so the object's own room has to count.
        private static int RoomOf(Component thing)
        {
            BiomeGenerator biome = BiomeGenerator.Instance;
            GenerateRoom room = null;
            for (Transform at = thing.transform; at != null && room == null; at = at.parent) room = at.GetComponent<GenerateRoom>();
            if (room == null) return biome.CurrentRoom?.Seed ?? biome.Seed;
            // Ordinary rooms all have the same name and are filled only once they have their seed.
            return room.name.StartsWith(biome.GeneratorRoomPrefab.name, StringComparison.Ordinal)
                ? room.Seed : Hash(Plugin.Runtime.CrusadeSync.FloorSeed, room.name);
        }

        private static int Hash(int seed, string text)
        {
            unchecked
            {
                foreach (char c in text) seed = seed * 486187739 + c;
                return seed;
            }
        }

        // Native starts all pieces at once and lets them share one generator in loading order.
        internal static IEnumerator PlaceIslands(GenerateRoom room)
        {
            // Each piece begins by hiding its sprites, and a frame later the doors show theirs again. In turn, most pieces would only
            // get to it after that, so all of them do it now.
            foreach (IslandPiece piece in room.Pieces) piece.HideSprites();
            foreach (IslandPiece piece in room.Pieces)
            {
                Coroutine placed;
                SpritesHidden = true;
                try { placed = room.StartCoroutine(piece.InitIsland(RoomRandom(room), room.DecorationList.SpriteShapeSecondary)); }
                finally { SpritesHidden = false; }
                yield return placed;
            }
        }

        /// <summary>A piece is beginning whose sprites have been hidden already. By now they may be meant to be seen.</summary>
        internal static bool SpritesHidden { get; private set; }

        // Choosing the first piece already looks at the history and starts it over when everything was used. A room the host
        // built before is built from what was used back then, and changes nothing about what is used now.
        internal static IEnumerator Generated(GenerateRoom room, IEnumerator native)
        {
            if (!Active) return native;
            Remember(room.Seed);
            List<string> now = null;
            if (UsedBefore.TryGetValue(room.Seed, out List<string> before) && !Same(before, BiomeGenerator.UsedEncounters))
            {
                now = new List<string>(BiomeGenerator.UsedEncounters);
                Use(before);
            }
            return new Draw(native, room.Seed, now);
        }

        private static bool Same(List<string> a, List<string> b)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++) if (a[i] != b[i]) return false;
            return true;
        }

        private static void Use(List<string> encounters)
        {
            BiomeGenerator.UsedEncounters.Clear();
            BiomeGenerator.UsedEncounters.AddRange(encounters);
        }

        private static void Remember(int room)
        {
            if (BiomeGenerator.Instance == null) return;
            if (_biomeSeed != BiomeGenerator.Instance.Seed)
            {
                _biomeSeed = BiomeGenerator.Instance.Seed;
                UsedBefore.Clear();
            }
            if (!UsedBefore.ContainsKey(room)) UsedBefore[room] = new List<string>(BiomeGenerator.UsedEncounters);
        }

        internal static void WriteHistory(NetWriter w)
        {
            w.WriteInt32(_biomeSeed);
            Write(w, BiomeGenerator.UsedEncounters);
            w.WriteInt32(UsedBefore.Count);
            foreach (KeyValuePair<int, List<string>> room in UsedBefore)
            {
                w.WriteInt32(room.Key);
                Write(w, room.Value);
            }
            List<BiomeRoom> explored = BiomeGenerator.Instance.Rooms.FindAll(r => r.Visited || r.Discovered || r.Completed);
            w.WriteInt32(explored.Count);
            foreach (BiomeRoom room in explored)
            {
                w.WriteInt32(room.x);
                w.WriteInt32(room.y);
                w.WriteByte((byte)((room.Visited ? 1 : 0) | (room.Discovered ? 2 : 0) | (room.Completed ? 4 : 0) | (room.Hidden ? 8 : 0)));
            }
        }

        private static readonly List<(int X, int Y, byte State)> Explored = new List<(int, int, byte)>();
        private static readonly FastInvokeHandler RoomsVisited =
            MethodInvoker.GetHandler(AccessTools.PropertySetter(typeof(BiomeGenerator), nameof(BiomeGenerator.RoomsVisited)));

        // Someone who joins during a run finds the map as the host has uncovered it.
        internal static void MarkExplored()
        {
            foreach ((int x, int y, byte state) in Explored)
            {
                BiomeRoom room = BiomeRoom.GetRoom(x, y);
                if (room == null) continue;
                if ((state & 1) != 0 && !room.Visited)
                {
                    room.Visited = true;
                    RoomsVisited(BiomeGenerator.Instance, new object[] { BiomeGenerator.Instance.RoomsVisited + 1 });
                }
                room.Discovered |= (state & 2) != 0;
                room.Completed |= (state & 4) != 0;
                room.Hidden = (state & 8) != 0;
            }
            Explored.Clear();
        }

        internal static void ReadHistory(NetReader r)
        {
            int biome = r.ReadInt32();
            List<string> used = Read(r);
            int rooms = r.ReadInt32();
            if (rooms < 0 || rooms > MaxRooms) throw new System.IO.InvalidDataException("Room history");
            UsedBefore.Clear();
            for (int i = 0; i < rooms; i++)
            {
                int room = r.ReadInt32();
                UsedBefore[room] = Read(r);
            }
            int explored = r.ReadInt32();
            if (explored < 0 || explored > MaxRooms) throw new System.IO.InvalidDataException("Explored rooms");
            Explored.Clear();
            for (int i = 0; i < explored; i++) Explored.Add((r.ReadInt32(), r.ReadInt32(), r.ReadByte()));
            _biomeSeed = biome;
            Use(used);
        }

        private static void Write(NetWriter w, List<string> encounters)
        {
            w.WriteInt32(encounters.Count);
            foreach (string encounter in encounters) w.WriteString(encounter);
        }

        private static List<string> Read(NetReader r)
        {
            int count = r.ReadInt32();
            if (count < 0 || count > MaxEncounters) throw new System.IO.InvalidDataException("Encounter history");
            var result = new List<string>(count);
            for (int i = 0; i < count; i++) result.Add(r.ReadString());
            return result;
        }

        private sealed class Draw : IEnumerator
        {
            private readonly IEnumerator _native;
            private Random.State _state;
            private List<string> _usedAfter;

            public Draw(IEnumerator native, int seed, List<string> usedAfter = null)
            {
                _native = native;
                _usedAfter = usedAfter;
                Random.State outer = Random.state;
                Random.InitState(seed);
                _state = Random.state;
                Random.state = outer;
            }

            public object Current => _native.Current;
            public void Reset() => _native.Reset();

            public bool MoveNext()
            {
                Random.State outer = Random.state;
                Random.state = _state;
                _drawing++;
                try
                {
                    if (_native.MoveNext()) return true;
                    if (_usedAfter != null) Use(_usedAfter);
                    _usedAfter = null;
                    return false;
                }
                finally
                {
                    _drawing--;
                    _state = Random.state;
                    Random.state = outer;
                }
            }
        }
    }
}
