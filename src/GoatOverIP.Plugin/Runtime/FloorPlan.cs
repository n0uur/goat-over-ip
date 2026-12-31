using System.Collections;
using System.Collections.Generic;
using System.IO;
using GoatOverIP.Core.Net;
using HarmonyLib;
using MMBiomeGeneration;
using MMRoomGeneration;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    // Which rooms a floor has and what is behind each door. The seed alone does not decide that: the game also looks at the
    // state of the run, and at lists it has reordered on earlier floors. So the host's floor is the floor.
    internal static class FloorPlan
    {
        private const int MaxRooms = 512, Kept = 4;
        private const float Patience = 12f;
        private const byte NoConnection = 255;

        private enum Kind : ushort
        {
            Custom = 1, Weapon = 2, Hidden = 4, Built = 8, Boss = 16, Respawn = 32, DeathCat = 64, Yngya = 128, MysticShop = 256, Lore = 512
        }

        private static readonly AccessTools.FieldRef<BiomeGenerator, int> StartX = AccessTools.FieldRefAccess<BiomeGenerator, int>("StartX");
        private static readonly AccessTools.FieldRef<BiomeGenerator, int> StartY = AccessTools.FieldRefAccess<BiomeGenerator, int>("StartY");
        private static readonly AccessTools.FieldRef<BiomeGenerator, BiomeRoom> LastRoom = AccessTools.FieldRefAccess<BiomeGenerator, BiomeRoom>("lastRoom");

        // Host: the floor being played, as it was before anybody walked through it.
        private static byte[] _current;
        // Client: what the host has sent, by seed.
        private static readonly List<(int Seed, byte[] Plan)> Received = new List<(int, byte[])>();

        internal static void Clear() => Received.Clear();

        internal static byte[] Current => _current ?? new byte[0];

        internal static void Receive(byte[] plan)
        {
            if (plan.Length == 0) return;
            Received.Add((new NetReader(plan).ReadInt32(), plan));
            if (Received.Count > Kept) Received.RemoveAt(0);
        }

        // Runs when all rooms have been chosen and before any of them is created.
        internal static IEnumerator Follow(BiomeGenerator biome, IEnumerator native)
        {
            MultiplayerRuntime runtime = Plugin.Runtime;
            if (runtime?.Session?.IsClient == true)
            {
                float since = Time.unscaledTime;
                byte[] plan;
                while ((plan = Received.Find(p => p.Seed == biome.Seed).Plan) == null && runtime.Session.IsActive && Time.unscaledTime - since < Patience)
                    yield return null;
                if (plan == null) runtime.Log.Warn($"[FLOOR] The host's plan for seed {biome.Seed} did not arrive.");
                else
                {
                    byte[] own = Write(biome);
                    if (!Same(own, plan))
                    {
                        Read(new NetReader(plan), biome);
                        runtime.Log.Info($"[FLOOR] Built the host's floor of {biome.Rooms.Count} rooms for seed {biome.Seed}; this one differed.");
                    }
                }
            }
            else
            {
                _current = Write(biome);
                runtime?.SendFloorPlan(_current);
            }
            while (native.MoveNext()) yield return native.Current;
        }

        private static bool Same(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        private static byte[] Write(BiomeGenerator biome)
        {
            var w = new NetWriter(1024);
            w.WriteInt32(biome.Seed);
            w.WriteInt32(StartX(biome));
            w.WriteInt32(StartY(biome));
            WriteReference(w, biome, biome.RoomEntrance);
            WriteReference(w, biome, biome.RoomExit);
            WriteReference(w, biome, LastRoom(biome));
            w.WriteInt32(biome.Rooms.Count);
            foreach (BiomeRoom room in biome.Rooms)
            {
                w.WriteInt32(room.x);
                w.WriteInt32(room.y);
                w.WriteInt32(room.Seed);
                w.WriteInt32(room.Distance);
                Kind kind = 0;
                if (room.IsCustom) kind |= Kind.Custom;
                if (room.HasWeapon) kind |= Kind.Weapon;
                if (room.Hidden) kind |= Kind.Hidden;
                if (room.Generated) kind |= Kind.Built;
                if (room.IsBoss) kind |= Kind.Boss;
                if (room.IsRespawnRoom) kind |= Kind.Respawn;
                if (room.IsDeathCatRoom) kind |= Kind.DeathCat;
                if (room.IsYngyaRoom) kind |= Kind.Yngya;
                if (room.IsMysticShopRoom) kind |= Kind.MysticShop;
                if (biome.LoreTotemRooms.Contains(room)) kind |= Kind.Lore;
                w.WriteUInt16((ushort)kind);
                w.WriteString(room.GameObjectPath ?? string.Empty);
                // Rooms without a path are made from a prefab of the dungeon itself.
                w.WriteString(string.IsNullOrEmpty(room.GameObjectPath) && room.GameObject != null ? room.GameObject.name : string.Empty);
                WriteConnection(w, room.N_Room);
                WriteConnection(w, room.E_Room);
                WriteConnection(w, room.S_Room);
                WriteConnection(w, room.W_Room);
            }
            return w.ToArray();
        }

        private static void Read(NetReader r, BiomeGenerator biome)
        {
            r.ReadInt32();
            int startX = r.ReadInt32(), startY = r.ReadInt32();
            int entrance = r.ReadInt32(), exit = r.ReadInt32(), last = r.ReadInt32();
            int count = r.ReadInt32();
            if (count <= 0 || count > MaxRooms) throw new InvalidDataException("Floor plan");

            // The game makes these once per run and keeps them, so the host's later floors no longer list them. A client that
            // joined on such a floor has just planned its own and needs them: without the first two nobody can die here.
            List<BiomeRoom> once = biome.Rooms.FindAll(room => room.IsRespawnRoom || room.IsDeathCatRoom || room.IsYngyaRoom);
            foreach (BiomeRoom room in biome.Rooms) if (!once.Contains(room)) room.Clear();
            var rooms = new List<BiomeRoom>(count);
            var doors = new List<(byte Type, bool Leads)[]>(count);
            biome.LoreTotemRooms.Clear();
            for (int i = 0; i < count; i++)
            {
                int x = r.ReadInt32(), y = r.ReadInt32(), seed = r.ReadInt32(), distance = r.ReadInt32();
                var kind = (Kind)r.ReadUInt16();
                string path = r.ReadString(), prefab = r.ReadString();
                var room = new BiomeRoom(x, y, seed, prefab.Length == 0 ? null : biome.CustomRooms.Find(c => c.prefab != null && c.prefab.name == prefab)?.prefab)
                {
                    Distance = distance,
                    GameObjectPath = path.Length == 0 ? null : path,
                    IsCustom = (kind & Kind.Custom) != 0,
                    HasWeapon = (kind & Kind.Weapon) != 0,
                    Hidden = (kind & Kind.Hidden) != 0,
                    Generated = (kind & Kind.Built) != 0,
                    IsBoss = (kind & Kind.Boss) != 0,
                    IsRespawnRoom = (kind & Kind.Respawn) != 0,
                    IsDeathCatRoom = (kind & Kind.DeathCat) != 0,
                    IsYngyaRoom = (kind & Kind.Yngya) != 0,
                    IsMysticShopRoom = (kind & Kind.MysticShop) != 0
                };
                if (room.IsRespawnRoom) SetRoom(biome, nameof(BiomeGenerator.RespawnRoom), room);
                if (room.IsDeathCatRoom) SetRoom(biome, nameof(BiomeGenerator.DeathCatRoom), room);
                if (room.IsYngyaRoom) SetRoom(biome, nameof(BiomeGenerator.YngyaRoom), room);
                if (room.IsMysticShopRoom) SetRoom(biome, nameof(BiomeGenerator.MysticSellerRoom), room);
                if ((kind & Kind.Lore) != 0) biome.LoreTotemRooms.Add(room);
                rooms.Add(room);
                var sides = new (byte, bool)[4];
                for (int side = 0; side < 4; side++) sides[side] = (r.ReadByte(), r.ReadBool());
                doors.Add(sides);
            }
            foreach (BiomeRoom room in once)
            {
                if (rooms.Exists(r2 => r2.IsRespawnRoom == room.IsRespawnRoom && r2.IsDeathCatRoom == room.IsDeathCatRoom && r2.IsYngyaRoom == room.IsYngyaRoom))
                    room.Clear();
                else rooms.Add(room);
            }
            for (int i = 0; i < count; i++)
            {
                BiomeRoom room = rooms[i];
                room.N_Room = Connect(doors[i][0], room.x, room.y + 1);
                room.E_Room = Connect(doors[i][1], room.x + 1, room.y);
                room.S_Room = Connect(doors[i][2], room.x, room.y - 1);
                room.W_Room = Connect(doors[i][3], room.x - 1, room.y);
            }
            biome.Rooms = rooms;
            StartX(biome) = startX;
            StartY(biome) = startY;
            biome.RoomEntrance = entrance < 0 ? null : rooms[entrance];
            biome.RoomExit = exit < 0 ? null : rooms[exit];
            LastRoom(biome) = last < 0 ? null : rooms[last];
        }

        private static void SetRoom(BiomeGenerator biome, string property, BiomeRoom room) =>
            AccessTools.PropertySetter(typeof(BiomeGenerator), property).Invoke(biome, new object[] { room });

        private static void WriteReference(NetWriter w, BiomeGenerator biome, BiomeRoom room) => w.WriteInt32(room == null ? -1 : biome.Rooms.IndexOf(room));

        private static void WriteConnection(NetWriter w, RoomConnection connection)
        {
            w.WriteByte(connection == null ? NoConnection : (byte)connection.ConnectionType);
            w.WriteBool(connection?.Room != null);
        }

        private static RoomConnection Connect((byte Type, bool Leads) door, int x, int y)
        {
            if (door.Type == NoConnection) return null;
            var connection = new RoomConnection(door.Leads ? BiomeRoom.GetRoom(x, y) : null);
            connection.SetConnection((GenerateRoom.ConnectionTypes)door.Type);
            return connection;
        }
    }
}
