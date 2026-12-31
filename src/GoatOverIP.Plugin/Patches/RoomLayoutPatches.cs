using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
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

        // Bushes that close off parts of a room, grass and animals are strewn tile by tile. Animals try places until one is free, which
        // takes more or fewer throws depending on what is already loaded. So every tile has dice of its own.
        [HarmonyPatch]
        private static class TilePatch
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                yield return AccessTools.DeclaredMethod(typeof(GenerateRoom), "PlaceNoiseDecorations");
                yield return AccessTools.DeclaredMethod(typeof(GenerateRoom), "PlacePerlinCritters");
            }

            private static void Prefix(GenerateRoom __instance, float __0, float __1, MethodBase __originalMethod, ref System.Random ___RandomSeed,
                out (Random.State Unity, System.Random Room)? __state)
            {
                __state = null;
                if (!RoomLayout.IsDrawing) return;
                __state = (Random.state, ___RandomSeed);
                int seed = unchecked(((__instance.Seed * 486187739 + Mathf.RoundToInt(__0 * 4f)) * 486187739 + Mathf.RoundToInt(__1 * 4f)) * 31 + __originalMethod.Name.Length);
                Random.InitState(seed);
                ___RandomSeed = new System.Random(seed);
            }

            private static void Finalizer(ref System.Random ___RandomSeed, (Random.State Unity, System.Random Room)? __state)
            {
                if (!__state.HasValue) return;
                Random.state = __state.Value.Unity;
                ___RandomSeed = __state.Value.Room;
            }
        }

        // Grass and small plants keep clear of what stands in the room. Props and other plants appear when their files are loaded, so
        // one machine would leave room for something the other does not see yet. Only what belongs to the room itself counts.
        [HarmonyPatch]
        private static class ClearGroundPatch
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                yield return AccessTools.DeclaredMethod(typeof(GenerateRoom), "PrimarySpriteShapeNoiseDecortations");
                yield return AccessTools.DeclaredMethod(typeof(GenerateRoom), "SecondarySpriteShapeNoiseDecortations");
            }

            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                int found = 0;
                foreach (CodeInstruction instruction in instructions)
                {
                    if (instruction.operand is MethodInfo { Name: "GetComponentsInChildren", ReturnType: var type } && type == typeof(Collider2D[]))
                    {
                        found++;
                        instruction.opcode = OpCodes.Call;
                        instruction.operand = AccessTools.Method(typeof(ClearGroundPatch), nameof(Standing));
                    }
                    yield return instruction;
                }
                if (found != 1) throw new MissingMethodException("GenerateRoom no longer looks for obstacles below its plants");
            }

            private static Collider2D[] Standing(Component room)
            {
                Collider2D[] all = room.GetComponentsInChildren<Collider2D>();
                return RoomLayout.IsDrawing ? Array.FindAll(all, c => !IsLoaded(c.transform, room.transform)) : all;
            }

            private static bool IsLoaded(Transform at, Transform room)
            {
                Transform scenery = GenerateRoom.Instance != null && GenerateRoom.Instance.SceneryTransform != null ? GenerateRoom.Instance.SceneryTransform.transform : null;
                for (; at != null && at != room; at = at.parent)
                {
                    if (at == scenery) return true;
                    if (at.name.EndsWith("(Clone)", StringComparison.Ordinal) && at.GetComponent<IslandPiece>() == null) return true;
                }
                return false;
            }
        }

        [HarmonyPatch(typeof(BiomeGenerator), nameof(BiomeGenerator.GetRandomPositionInIsland))]
        private static class FreePlacePatch
        {
            private static void Prefix(out Random.State? __state) => __state = RoomLayout.IsDrawing ? Random.state : (Random.State?)null;

            private static void Finalizer(Random.State? __state)
            {
                if (!__state.HasValue) return;
                // One step on, whatever the search took, so that the next one starts somewhere else.
                Random.state = __state.Value;
                _ = Random.value;
            }
        }

        // The native enumerator has not started yet and is dropped.
        [HarmonyPostfix, HarmonyPatch(typeof(GenerateRoom), "DisableIslands")]
        private static void DisableIslands(GenerateRoom __instance, ref IEnumerator __result)
        {
            if (RoomLayout.Active) __result = RoomLayout.PlaceIslands(__instance);
        }

        [HarmonyPrefix, HarmonyPatch(typeof(IslandPiece), nameof(IslandPiece.HideSprites))]
        private static bool HideSprites() => !RoomLayout.SpritesHidden;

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

        // Trees, rocks, bushes and weeds of resource rooms stand on the same grid as buildings.
        [HarmonyPatch(typeof(StructureManager), nameof(StructureManager.PlaceRubble), typeof(FollowerLocation), typeof(List<Structures_PlacementRegion>))]
        private static class ResourcePatch
        {
            internal static bool Filling;

            private static readonly MemberInfo Dice = (MemberInfo)AccessTools.Property(typeof(LocationManager), "Random") ?? AccessTools.Field(typeof(LocationManager), "Random");

            private static void Prefix(FollowerLocation location, out Random.State? __state)
            {
                __state = null;
                if (!RoomLayout.Active || location == FollowerLocation.Base) return;
                __state = Random.state;
                Filling = true;
                int seed = unchecked(Plugin.Runtime.CrusadeSync.FloorSeed * 31 + (int)location);
                Random.InitState(seed);
                if (!LocationManager.LocationManagers.TryGetValue(location, out LocationManager manager) || manager == null) return;
                if (Dice is PropertyInfo property) property.SetValue(manager, new System.Random(seed));
                else ((FieldInfo)Dice).SetValue(manager, new System.Random(seed));
            }

            private static void Finalizer(Random.State? __state)
            {
                if (!__state.HasValue) return;
                Filling = false;
                Random.state = __state.Value;
            }
        }

        // What is placed throws dice of its own when it appears, at once or later depending on what is already loaded.
        [HarmonyPatch]
        private static class ResourceAppearsPatch
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                foreach (MethodInfo method in AccessTools.GetDeclaredMethods(typeof(StructureManager)))
                    if ((method.Name == "PlaceWeed" || method.Name == "BuildStructure") && !method.IsGenericMethodDefinition) yield return method;
            }

            private static void Prefix(out Random.State? __state) => __state = ResourcePatch.Filling ? Random.state : (Random.State?)null;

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
                // One, two or three free cards.
                yield return AccessTools.DeclaredMethod(typeof(RandomChildPickerWeighted), "Start");
                // Extra trees and stones, what an offering asks for, which hearts and chalices there are, whose looks the sherpa has.
                yield return AccessTools.DeclaredMethod(typeof(RewardRoomLocationManager), "Awake");
                yield return AccessTools.DeclaredMethod(typeof(Interaction_Offering), "Start");
                yield return AccessTools.DeclaredMethod(typeof(SingleChoiceRewardHeartShop), "OnEnable");
                yield return AccessTools.DeclaredMethod(typeof(Interaction_ChaliceManager), "Start");
                yield return AccessTools.DeclaredMethod(typeof(Interaction_Sherpa), "Start");
                yield return AccessTools.DeclaredMethod(typeof(RandomSpritePicker), "Start");
                yield return AccessTools.DeclaredMethod(typeof(DecorationPercentageSelector), "Start");
                yield return AccessTools.DeclaredMethod(typeof(RandomResource), "Awake");
                yield return AccessTools.DeclaredMethod(typeof(SpawnItemsWithinPolygon), "OnEnable");
                yield return AccessTools.DeclaredMethod(typeof(RandomBushPicker), "UpdateObject");
                yield return AccessTools.DeclaredMethod(typeof(RandomGrassPicker), "UpdateGrass");
                yield return AccessTools.DeclaredMethod(typeof(WeedManager), "Start");
                // Who waits to be rescued: looks, name and traits.
                yield return AccessTools.DeclaredMethod(typeof(Interaction_Follower), "Start");
                yield return AccessTools.DeclaredMethod(typeof(Interaction_FirstFreeFollower), "Start");
                yield return AccessTools.DeclaredMethod(typeof(Interaction_FollowerDessentingChoice), "Start");
                yield return AccessTools.DeclaredMethod(typeof(FollowerInfoManager), "OnEnable");
                // Which line somebody says in passing.
                yield return AccessTools.DeclaredMethod(typeof(SimpleBarkRepeating), "Start");
                yield return AccessTools.DeclaredMethod(typeof(SimpleBarkRepeating), "CreateConversationObject");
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
