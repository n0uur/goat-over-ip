using System;
using System.Collections.Generic;
using System.IO;
using GoatOverIP.Core.Net;
using HarmonyLib;
using Map;
using MMBiomeGeneration;
using MMRoomGeneration;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    // The host's route through a run, for every step on it and for someone who joins later. Every floor after the first
    // is built from the place chosen on the map, and a route chosen by the host means nothing on another map.
    internal static class RunMap
    {
        private const int MaxLayers = 64, MaxNodes = 256;

        internal sealed class Snapshot
        {
            public string Config;
            public readonly List<List<(Node Node, bool Placed)>> Layers = new List<List<(Node, bool)>>();
            public List<Point> Path;
            public bool CanShuffle, RandomWalk;
            public int EndlessLevel;
            public readonly List<BiomeGenerator.OverrideRoom> Rooms = new List<BiomeGenerator.OverrideRoom>();
            // Loading the dungeon scene replaces the blueprints, so they are looked up when the map is used.
            public readonly Dictionary<Node, string> Blueprints = new Dictionary<Node, string>();
        }

        private static readonly AccessTools.FieldRef<MapManager, bool> CanShuffle = AccessTools.FieldRefAccess<MapManager, bool>("_canShuffle");
        private static readonly FastInvokeHandler SetMap = MethodInvoker.GetHandler(AccessTools.PropertySetter(typeof(MapManager), nameof(MapManager.CurrentMap)));
        internal static void Write(NetWriter w)
        {
            MapManager manager = MapManager.Instance;
            bool started = manager != null && manager.CurrentMap != null && manager.CurrentMap.path.Count > 0;
            w.WriteBool(started);
            if (!started) return;

            Map.Map map = manager.CurrentMap;
            w.WriteString(map.configName);
            w.WriteBool(CanShuffle(manager));
            w.WriteInt32(GameManager.DungeonEndlessLevel);
            w.WriteInt32(MapGenerator.Nodes.Count);
            foreach (List<Node> layer in MapGenerator.Nodes)
            {
                w.WriteInt32(layer.Count);
                foreach (Node node in layer)
                {
                    w.WriteBool(map.nodes.Contains(node));
                    WritePoint(w, node.point);
                    w.WriteInt32((int)node.nodeType);
                    w.WriteString(node.blueprint.name);
                    w.WriteString(node.Modifier != null ? node.Modifier.name : string.Empty);
                    w.WriteSingle(node.position.x);
                    w.WriteSingle(node.position.y);
                    w.WriteBool(node.Hidden);
                    w.WriteBool(node.CanBeHidden);
                    w.WriteInt32((int)node.DungeonLocation);
                    WritePoints(w, node.incoming);
                    WritePoints(w, node.outgoing);
                }
            }
            WritePoints(w, map.path);

            BiomeGenerator biome = BiomeGenerator.Instance;
            w.WriteBool(biome.OverrideRandomWalk);
            w.WriteInt32(biome.OverrideRandomWalk ? biome.OverrideRooms.Count : 0);
            if (!biome.OverrideRandomWalk) return;
            foreach (BiomeGenerator.OverrideRoom room in biome.OverrideRooms)
            {
                w.WriteInt32(room.x);
                w.WriteInt32(room.y);
                w.WriteByte((byte)room.North);
                w.WriteByte((byte)room.East);
                w.WriteByte((byte)room.South);
                w.WriteByte((byte)room.West);
                w.WriteByte((byte)room.Generated);
                w.WriteString(room.PrefabPath);
                w.WriteBool(room.RoomActive);
            }
        }

        // Null before the first look at the map.
        internal static Snapshot Read(NetReader r)
        {
            if (!r.ReadBool()) return null;
            var map = new Snapshot { Config = r.ReadString(), CanShuffle = r.ReadBool(), EndlessLevel = r.ReadInt32() };

            // Node's constructor rolls whether it is hidden.
            UnityEngine.Random.State random = UnityEngine.Random.state;
            NodeBlueprint unknown = ScriptableObject.CreateInstance<NodeBlueprint>();
            Dictionary<string, DungeonModifier> modifiers = ByName(Resources.LoadAll<DungeonModifier>("Data/Dungeon Modifiers"));
            for (int layers = Count(r, MaxLayers); layers > 0; layers--)
            {
                var layer = new List<(Node, bool)>();
                for (int nodes = Count(r, MaxNodes); nodes > 0; nodes--) layer.Add(ReadNode(r, map, unknown, modifiers));
                map.Layers.Add(layer);
            }
            UnityEngine.Random.state = random;
            UnityEngine.Object.Destroy(unknown);
            map.Path = ReadPoints(r);

            map.RandomWalk = r.ReadBool();
            for (int rooms = Count(r, MaxNodes); rooms > 0; rooms--)
                map.Rooms.Add(new BiomeGenerator.OverrideRoom
                {
                    x = r.ReadInt32(),
                    y = r.ReadInt32(),
                    North = (GenerateRoom.ConnectionTypes)r.ReadByte(),
                    East = (GenerateRoom.ConnectionTypes)r.ReadByte(),
                    South = (GenerateRoom.ConnectionTypes)r.ReadByte(),
                    West = (GenerateRoom.ConnectionTypes)r.ReadByte(),
                    Generated = (BiomeGenerator.FixedRoom.Generate)r.ReadByte(),
                    PrefabPath = r.ReadString(),
                    RoomActive = r.ReadBool()
                });
            return map;
        }

        private static (Node, bool) ReadNode(NetReader r, Snapshot map, NodeBlueprint unknown, Dictionary<string, DungeonModifier> modifiers)
        {
            bool placed = r.ReadBool();
            Point point = ReadPoint(r);
            var type = (NodeType)r.ReadInt32();
            string name = r.ReadString();
            modifiers.TryGetValue(r.ReadString(), out DungeonModifier modifier);
            var node = new Node(type, unknown, point, FollowerLocation.None, modifier)
            {
                position = new Vector2(r.ReadSingle(), r.ReadSingle()),
                Hidden = r.ReadBool(),
                CanBeHidden = r.ReadBool(),
                DungeonLocation = (FollowerLocation)r.ReadInt32(),
                incoming = ReadPoints(r),
                outgoing = ReadPoints(r)
            };
            map.Blueprints[node] = name;
            return (node, placed);
        }

        // `floor` also takes over how the current floor is built, for someone who has not built it yet.
        internal static void Install(Snapshot map, BiomeGenerator biome, bool floor)
        {
            MapManager manager = MapManager.Instance;
            Dictionary<string, NodeBlueprint> blueprints = ByName(Resources.FindObjectsOfTypeAll<NodeBlueprint>());
            foreach (KeyValuePair<Node, string> node in map.Blueprints)
            {
                if (!blueprints.TryGetValue(node.Value, out NodeBlueprint blueprint)) throw new InvalidDataException("Unknown place on the map: " + node.Value);
                node.Key.blueprint = blueprint;
            }

            var placed = new List<Node>();
            MapGenerator.config = manager.DungeonConfig;
            MapGenerator.Nodes.Clear();
            foreach (List<(Node Node, bool Placed)> layer in map.Layers)
            {
                var nodes = new List<Node>();
                foreach ((Node node, bool onMap) in layer)
                {
                    nodes.Add(node);
                    if (onMap) placed.Add(node);
                }
                MapGenerator.Nodes.Add(nodes);
            }
            SetMap(manager, new object[] { new Map.Map(map.Config, placed, map.Path) });
            manager.MapGenerated = true;
            CanShuffle(manager) = map.CanShuffle;
            GameManager.DungeonEndlessLevel = map.EndlessLevel;
            DungeonModifier.SetActiveModifier(manager.CurrentNode?.Modifier);
            if (!floor) return;
            biome.OverrideRandomWalk = map.RandomWalk;
            if (map.RandomWalk) biome.OverrideRooms = map.Rooms;
        }

        private static Dictionary<string, T> ByName<T>(IEnumerable<T> assets) where T : UnityEngine.Object
        {
            var result = new Dictionary<string, T>(StringComparer.Ordinal);
            foreach (T asset in assets) if (!string.IsNullOrEmpty(asset.name)) result[asset.name] = asset;
            return result;
        }

        private static int Count(NetReader r, int max)
        {
            int count = r.ReadInt32();
            if (count < 0 || count > max) throw new InvalidDataException("Run map");
            return count;
        }

        private static void WritePoint(NetWriter w, Point point)
        {
            w.WriteInt32(point.x);
            w.WriteInt32(point.y);
        }

        private static Point ReadPoint(NetReader r) => new Point(r.ReadInt32(), r.ReadInt32());

        private static void WritePoints(NetWriter w, List<Point> points)
        {
            w.WriteInt32(points.Count);
            foreach (Point point in points) WritePoint(w, point);
        }

        private static List<Point> ReadPoints(NetReader r)
        {
            var points = new List<Point>();
            for (int left = Count(r, MaxNodes); left > 0; left--) points.Add(ReadPoint(r));
            return points;
        }
    }
}
