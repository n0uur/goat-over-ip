using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using GoatOverIP.Plugin.Runtime;
using HarmonyLib;
using MMBiomeGeneration;
using MMRoomGeneration;
using UnityEngine;
using Random = UnityEngine.Random;

namespace GoatOverIP.Plugin.Patches
{
    [HarmonyPatch]
    internal static class RoomLayoutPatches
    {
        [HarmonyPostfix, HarmonyPatch(typeof(BiomeGenerator), "InstantiatePrefabs")]
        private static void InstantiatePrefabs(BiomeGenerator __instance, ref IEnumerator __result) =>
            __result = FloorPlan.Follow(__instance, __result);

        [HarmonyPostfix, HarmonyPatch(typeof(GenerateRoom), "Generate", new Type[0])]
        private static void Generate(GenerateRoom __instance, ref IEnumerator __result) =>
            __result = RoomLayout.Generated(__instance, __result);

        [HarmonyPostfix, HarmonyPatch(typeof(GenerateRoom), "SpawnDecorations")]
        private static void SpawnDecorations(GenerateRoom __instance, ref IEnumerator __result) =>
            __result = RoomLayout.Seeded(__result, __instance.Seed ^ 0x5EED);

        // The native enumerator has not started yet and is dropped.
        [HarmonyPostfix, HarmonyPatch(typeof(GenerateRoom), "DisableIslands")]
        private static void DisableIslands(GenerateRoom __instance, ref IEnumerator __result)
        {
            if (RoomLayout.Active) __result = RoomLayout.PlaceIslands(__instance);
        }

        [HarmonyPostfix, HarmonyPatch(typeof(DungeonObjectInstantiator), "Spawn")]
        private static void PlaceProp(DungeonObjectInstantiator __instance, ref IEnumerator __result)
        {
            if (RoomLayout.Active) __result = RoomLayout.Seeded(__result, RoomLayout.SeedOf(__instance));
        }

        // All props of a kind look the same within a room. Native keeps that choice in a static table, which can still hold
        // another room's or run's; the seed alone already gives every prop of a kind the same choice.
        [HarmonyPostfix, HarmonyPatch(typeof(BreakableDecorationObject), "Load")]
        private static void DressProp(BreakableDecorationObject __instance, ref IEnumerator __result)
        {
            if (!RoomLayout.Active || __instance.DestructableAsset == null) return;
            BreakableDecorationObject.AssignedDecorationObject.Remove(__instance.DestructableAsset);
            BreakableDecorationObject.AssignedDecorationReference.Remove(__instance.DestructableAsset);
            __result = RoomLayout.Seeded(__result, RoomLayout.SeedOf(__instance, __instance.DestructableAsset.name));
        }

        [HarmonyPatch(typeof(ObjectPool), nameof(ObjectPool.Spawn), typeof(string), typeof(Vector3), typeof(Quaternion),
            typeof(Transform), typeof(Action<GameObject>), typeof(bool))]
        private static class DecorationSpawnPatch
        {
            private static void Prefix(out Random.State? __state) => __state = RoomLayout.IsDrawing ? Random.state : (Random.State?)null;

            private static void Finalizer(Random.State? __state)
            {
                if (__state.HasValue) Random.state = __state.Value;
            }
        }

        // Scripts inside encounter prefabs that pick what the room shows.
        [HarmonyPatch]
        private static class PickerPatch
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                yield return AccessTools.DeclaredMethod(typeof(RandomObjectPicker), "Start");
                yield return AccessTools.DeclaredMethod(typeof(RandomInstantiator), "Start");
                yield return AccessTools.DeclaredMethod(typeof(RandomEnable), "OnEnable");
                yield return AccessTools.DeclaredMethod(typeof(randomChildPicker), "Start");
                yield return AccessTools.DeclaredMethod(typeof(RandomSpritePicker), "Start");
                yield return AccessTools.DeclaredMethod(typeof(DecorationPercentageSelector), "Start");
                yield return AccessTools.DeclaredMethod(typeof(RandomResource), "Awake");
                yield return AccessTools.DeclaredMethod(typeof(SpawnItemsWithinPolygon), "OnEnable");
                yield return AccessTools.DeclaredMethod(typeof(RandomBushPicker), "UpdateObject");
                yield return AccessTools.DeclaredMethod(typeof(RandomGrassPicker), "UpdateGrass");
            }

            private static void Prefix(MonoBehaviour __instance, out (Random.State Unity, System.Random Room)? __state)
            {
                __state = null;
                if (!RoomLayout.Active) return;
                BiomeRoom room = BiomeGenerator.Instance.CurrentRoom;
                __state = (Random.state, room?.RandomSeed);
                int seed = RoomLayout.SeedOf(__instance);
                Random.InitState(seed);
                if (room != null) room.RandomSeed = new System.Random(seed);
            }

            private static void Finalizer((Random.State Unity, System.Random Room)? __state)
            {
                if (!__state.HasValue) return;
                Random.state = __state.Value.Unity;
                BiomeRoom room = BiomeGenerator.Instance != null ? BiomeGenerator.Instance.CurrentRoom : null;
                if (room != null) room.RandomSeed = __state.Value.Room;
            }
        }
    }
}
