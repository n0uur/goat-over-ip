using GoatOverIP.Plugin.Runtime;
using HarmonyLib;
using MMBiomeGeneration;
using UnityEngine;

namespace GoatOverIP.Plugin.Patches
{
    [HarmonyPatch]
    public static class CrusadePatches
    {
        [HarmonyPrefix]
        [HarmonyPatch(typeof(Interaction_BaseDungeonDoor), "OnTriggerEnter2D")]
        private static bool DungeonGateTrigger(Interaction_BaseDungeonDoor __instance, Collider2D collision) =>
            Plugin.Runtime?.CrusadeSync?.InterceptGate(new NativeGate(__instance), collision) ?? true;

        [HarmonyPrefix]
        [HarmonyPatch(typeof(Inteaction_DoorRoomDoor), "OnTriggerEnter2D")]
        private static bool DoorRoomGateTrigger(Inteaction_DoorRoomDoor __instance, Collider2D collision) =>
            Plugin.Runtime?.CrusadeSync?.InterceptGate(new NativeGate(__instance), collision) ?? true;

        [HarmonyPrefix]
        [HarmonyPatch(typeof(Interaction_BaseDungeonDoor), nameof(Interaction_BaseDungeonDoor.GetFloor))]
        private static bool GateFloor(FollowerLocation __0) => !(Plugin.Runtime?.CrusadeSync?.ReplaceClientGateFloor(__0) ?? false);

        [HarmonyPrefix]
        [HarmonyPatch(typeof(Inteaction_DoorRoomDoor), nameof(Inteaction_DoorRoomDoor.GetFloor))]
        private static bool DoorRoomFloor(FollowerLocation __0) => GateFloor(__0);

        [HarmonyPostfix]
        [HarmonyPatch(typeof(Interaction_BaseDungeonDoor), "OpenDoor")]
        private static void GateChanged() => Plugin.Runtime?.DoorSync?.GateChanged();

        [HarmonyPostfix]
        [HarmonyPatch(typeof(Inteaction_DoorRoomDoor), "OpenDoor")]
        private static void DoorRoomGateChanged() => GateChanged();

        [HarmonyPrefix]
        [HarmonyPatch(typeof(Interaction_BaseDungeonDoor), nameof(Interaction_BaseDungeonDoor.OnInteract))]
        private static bool DungeonGateUnlock() => GateUnlockInteraction();

        [HarmonyPrefix]
        [HarmonyPatch(typeof(Inteaction_DoorRoomDoor), nameof(Inteaction_DoorRoomDoor.OnInteract))]
        private static bool GateUnlockInteraction()
        {
            var runtime = Plugin.Runtime;
            // Only the host runs the sacrificial ritual and changes the save's gate unlock state.
            return runtime == null || !runtime.Session.IsClient || runtime.DoorSync?.IsCoordinating != true;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(BiomeGenerator), nameof(BiomeGenerator.RandomiseSeed))]
        private static bool RandomiseSeed(BiomeGenerator __instance) =>
            !(Plugin.Runtime?.CrusadeSync?.ApplyPendingSeed(__instance, consume: false) ?? false);

        [HarmonyPrefix]
        [HarmonyPatch(typeof(BiomeGenerator), "GenerateRoutine")]
        private static void BeforeGenerateRoutine(BiomeGenerator __instance) => BeforeGeneration(__instance);

        [HarmonyPrefix]
        [HarmonyPatch(typeof(BiomeGenerator), nameof(BiomeGenerator.Generate))]
        private static void BeforeGeneration(BiomeGenerator __instance) =>
            Plugin.Runtime?.CrusadeSync?.BeforeGeneration(__instance);

        [HarmonyPrefix]
        [HarmonyPatch(typeof(BiomeGenerator), nameof(BiomeGenerator.Regenerate))]
        private static void BeforeRegeneration(BiomeGenerator __instance) =>
            Plugin.Runtime?.CrusadeSync?.PrepareRegenerationSeed(__instance);

        // ChangeRoom executes only after the native trigger has marked the door used, disabled players, and started a fade.
        // Intercept the trigger itself; direct scripted/teleport changes remain native.
        [HarmonyPrefix]
        [HarmonyPatch(typeof(Door), "OnTriggerEnter2D")]
        private static bool RoomExitTrigger(Door __instance, Collider2D collision) =>
            Plugin.Runtime?.CrusadeSync?.InterceptRoomExit(__instance, collision) ?? true;

        [HarmonyPrefix]
        [HarmonyPatch(typeof(BiomeGenerator), "ChangeRoomRoutine")]
        private static void BeforeRoomLoad()
        {
            Plugin.Runtime?.DoorSync?.BeginRoomLoad();
            Plugin.Runtime?.CombatSync?.ClearRoomEnemyRegistry();
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(BiomeGenerator), nameof(BiomeGenerator.PlacePlayer))]
        private static void AfterRoomPlacement() => Plugin.Runtime?.DoorSync?.EndRoomLoad();

        [HarmonyPrefix]
        [HarmonyPatch(typeof(RoomLockController), "OnTriggerExit2D")]
        private static bool RoomLockTrigger(Collider2D collision)
        {
            PlayerFarming player = collision ? collision.GetComponent<PlayerFarming>() : null;
            return player == null || Plugin.Runtime?.RemotePlayers?.IsRemotePlayer(player) != true;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(RoomLockController), nameof(RoomLockController.RoomCompleted))]
        private static bool BeforeRoomCompletion(out BiomeRoom __state)
        {
            __state = BiomeGenerator.Instance == null ? null : BiomeGenerator.Instance.CurrentRoom;
            return Plugin.Runtime?.DoorSync?.ShouldRunNativeCompletion(__state) ?? true;
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(RoomLockController), nameof(RoomLockController.RoomCompleted))]
        private static void AfterRoomCompletion(bool wasCombatRoom, bool doorsDown, BiomeRoom __state) =>
            Plugin.Runtime?.DoorSync?.HostCompleted(__state, wasCombatRoom, doorsDown);
    }
}
