using HarmonyLib;
using GoatOverIP.Core.Net;
using MMBiomeGeneration;
using MMRoomGeneration;
using MMTools;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace GoatOverIP.Plugin.Runtime
{
    internal readonly struct NativeGate
    {
        internal const byte Dungeon = 1;
        internal const byte DoorRoom = 2;
        private readonly Interaction_BaseDungeonDoor _dungeon;
        private readonly Inteaction_DoorRoomDoor _doorRoom;

        private static readonly AccessTools.FieldRef<Interaction_BaseDungeonDoor, bool> DungeonUsed =
            AccessTools.FieldRefAccess<Interaction_BaseDungeonDoor, bool>("Used");
        private static readonly AccessTools.FieldRef<Interaction_BaseDungeonDoor, bool> DungeonBlocking =
            AccessTools.FieldRefAccess<Interaction_BaseDungeonDoor, bool>("Blocking");
        private static readonly AccessTools.FieldRef<Interaction_BaseDungeonDoor, bool> DungeonUnlocked =
            AccessTools.FieldRefAccess<Interaction_BaseDungeonDoor, bool>("<Unlocked>k__BackingField");
        private static readonly AccessTools.FieldRef<Interaction_BaseDungeonDoor, Vector3> DungeonOpenPosition =
            AccessTools.FieldRefAccess<Interaction_BaseDungeonDoor, Vector3>("OpenDoorPosition");
        private static readonly AccessTools.FieldRef<Inteaction_DoorRoomDoor, bool> DoorRoomUsed =
            AccessTools.FieldRefAccess<Inteaction_DoorRoomDoor, bool>("Used");
        private static readonly AccessTools.FieldRef<Inteaction_DoorRoomDoor, bool> DoorRoomUnlocked =
            AccessTools.FieldRefAccess<Inteaction_DoorRoomDoor, bool>("Unlocked");
        private static readonly AccessTools.FieldRef<Inteaction_DoorRoomDoor, Vector3> DoorRoomOpenPosition =
            AccessTools.FieldRefAccess<Inteaction_DoorRoomDoor, Vector3>("OpenDoorPosition");
        private static readonly System.Reflection.MethodInfo DungeonTrigger = AccessTools.Method(typeof(Interaction_BaseDungeonDoor), "OnTriggerEnter2D");
        private static readonly System.Reflection.MethodInfo DoorRoomTrigger = AccessTools.Method(typeof(Inteaction_DoorRoomDoor), "OnTriggerEnter2D");
        private static readonly System.Reflection.MethodInfo DungeonOpen = AccessTools.Method(typeof(Interaction_BaseDungeonDoor), "OpenDoor");
        private static readonly System.Reflection.MethodInfo DoorRoomOpen = AccessTools.Method(typeof(Inteaction_DoorRoomDoor), "OpenDoor");

        internal NativeGate(Interaction_BaseDungeonDoor gate) { _dungeon = gate; _doorRoom = null; }
        internal NativeGate(Inteaction_DoorRoomDoor gate) { _dungeon = null; _doorRoom = gate; }
        internal Interaction Instance => _dungeon != null ? (Interaction)_dungeon : _doorRoom;
        internal byte Kind => _dungeon != null ? Dungeon : DoorRoom;
        internal FollowerLocation Location => _dungeon != null ? _dungeon.Location : _doorRoom.Location;
        internal string TargetScene => _dungeon != null ? _dungeon.SceneName : _doorRoom.SceneName;
        internal bool Blocking => _dungeon != null && DungeonBlocking(_dungeon);
        internal bool Used => _dungeon != null ? DungeonUsed(_dungeon) : DoorRoomUsed(_doorRoom);
        internal bool Open => _dungeon != null ? _dungeon.Unlocked && _dungeon.CollideForDoor.enabled :
            DoorRoomUnlocked(_doorRoom) && _doorRoom.CollideForDoor.enabled;
        internal bool CanEnter => Instance != null && Instance.isActiveAndEnabled && !Used && Open && !Blocking;

        internal void Activate(Collider2D playerCollider)
        {
            (_dungeon != null ? DungeonTrigger : DoorRoomTrigger).Invoke(Instance, new object[] { playerCollider });
        }

        internal void Apply(bool unlocked, bool blocking, bool open)
        {
            var unlockedDoors = DataManager.Instance.UnlockedDungeonDoor;
            if (unlocked && !unlockedDoors.Contains(Location)) unlockedDoors.Add(Location);
            else if (!unlocked) unlockedDoors.Remove(Location);

            if (Open == open && Blocking == blocking &&
                (_dungeon != null ? _dungeon.Unlocked : DoorRoomUnlocked(_doorRoom)) == open) return;

            if (_dungeon != null)
            {
                DungeonBlocking(_dungeon) = blocking;
                DungeonUnlocked(_dungeon) = open;
                _dungeon.DoorToMove.transform.localPosition = open ? DungeonOpenPosition(_dungeon) : Vector3.zero;
                _dungeon.DoorToMove.SetActive(!open);
                if (!open) _dungeon.Lights.SetActive(false);
                DungeonOpen.Invoke(_dungeon, null);
            }
            else
            {
                DoorRoomUnlocked(_doorRoom) = open;
                _doorRoom.DoorToMove.transform.localPosition = open ? DoorRoomOpenPosition(_doorRoom) : Vector3.zero;
                DoorRoomOpen.Invoke(_doorRoom, null);
            }
        }
    }

    internal static class NativeRoomExit
    {
        private static readonly AccessTools.FieldRef<Door, bool> Used = AccessTools.FieldRefAccess<Door, bool>("Used");
        private static readonly AccessTools.FieldRef<Door, bool> LoadingAssets = AccessTools.FieldRefAccess<Door, bool>("isLoadingAssets");
        private static readonly System.Reflection.MethodInfo Trigger = AccessTools.Method(typeof(Door), "OnTriggerEnter2D");

        internal static bool IsAvailable(Door door, PlayerFarming player) => player != null && !player.GoToAndStopping &&
            player.circleCollider2D != null && !MMTransition.IsPlaying && !Used(door) && !LoadingAssets(door);

        internal static bool Activate(Door door, PlayerFarming player)
        {
            if (!IsAvailable(door, player)) return false;
            Trigger.Invoke(door, new object[] { player.circleCollider2D });
            return Used(door);
        }

        internal static bool IsUsed(Door door) => door != null && Used(door);

        internal static bool TryDescribe(Door door, BiomeGenerator biome, bool requireOpen, out RoomExit exit)
        {
            exit = default;
            if (door == null || !door.isActiveAndEnabled || door.gameObject.scene != SceneManager.GetActiveScene()) return false;
            RoomLockController locked = door.RoomLockController;
            if (requireOpen && !RoomExitPolicy.LocksPermitTraversal(door.RequiresUnlocking,
                locked != null && locked.ForcedLocked, locked != null && locked.isActiveAndEnabled, locked != null && locked.Open)) return false;

            BiomeRoom room = biome.CurrentRoom;
            GenerateRoom.ConnectionTypes connection = door.ConnectionType;
            int x = room.x;
            int y = room.y;
            switch (connection)
            {
                case GenerateRoom.ConnectionTypes.True:
                case GenerateRoom.ConnectionTypes.Boss:
                case GenerateRoom.ConnectionTypes.Tarot:
                case GenerateRoom.ConnectionTypes.WeaponShop:
                case GenerateRoom.ConnectionTypes.RelicShop:
                case GenerateRoom.ConnectionTypes.LoreStoneRoom:
                    RoomConnection neighbor;
                    switch (door.direction)
                    {
                        case Door.Direction.North: neighbor = room.N_Room; ++y; break;
                        case Door.Direction.East: neighbor = room.E_Room; ++x; break;
                        case Door.Direction.South: neighbor = room.S_Room; --y; break;
                        case Door.Direction.West: neighbor = room.W_Room; --x; break;
                        default: return false;
                    }
                    if (neighbor?.Room == null || neighbor.Room.x != x || neighbor.Room.y != y || (requireOpen && neighbor.Room.Hidden)) return false;
                    break;
                case GenerateRoom.ConnectionTypes.DungeonFirstRoom:
                    if (biome.RoomEntrance == null) return false;
                    x = biome.RoomEntrance.x;
                    y = biome.RoomEntrance.y;
                    if (BiomeRoom.GetRoom(x, y) == null || (room.x == x && room.y == y)) return false;
                    break;
                case GenerateRoom.ConnectionTypes.NextLayer:
                case GenerateRoom.ConnectionTypes.DoorRoom:
                    break;
                case GenerateRoom.ConnectionTypes.Entrance:
                case GenerateRoom.ConnectionTypes.Exit:
                    // In a dungeon the vanilla branch otherwise sets Used/disables input without opening a map.
                    if (!door.ForceReturnToBase && !door.ForceReturnToDoorRoom && !door.ForceReturnToLambTown && !door.ForceReturnToGraveyard) return false;
                    break;
                default:
                    return false;
            }
            exit = new RoomExit((byte)door.direction, (int)connection, x, y);
            return true;
        }
    }
}
