using System;
using System.Collections.Generic;
using System.Reflection;
using GoatOverIP.Plugin.Runtime;
using HarmonyLib;
using UnityEngine;

namespace GoatOverIP.Plugin.Patches
{
    [HarmonyPatch]
    internal static class StructurePatches
    {
        private static StructureSyncService Sync => Plugin.Runtime?.StructureSync;
        private static bool Guest => Sync?.Guest == true;
        private static bool Applying => Sync?.IsApplyingStructureFromNet == true;

        // ---------------- WHAT EXISTS ----------------

        [HarmonyPostfix, HarmonyPatch(typeof(StructureManager), nameof(StructureManager.AddStructure))]
        private static void AddStructure(StructuresData data, bool emitParticles) => Sync?.OnAdded(data, emitParticles);

        [HarmonyPrefix, HarmonyPatch(typeof(StructureManager), nameof(StructureManager.RemoveStructure))]
        private static void RemoveStructure(StructureBrain brain) => Sync?.OnRemoving(brain);

        [HarmonyPostfix, HarmonyPatch(typeof(StructuresData), nameof(StructuresData.CreateStructure))]
        private static void CreateStructure(StructuresData __instance) => Sync?.OnCreated(__instance);

        // A finished upgrade takes over the old building's ID. Only the host finishes buildings, and an adopted record
        // already has the ID the host settled on.
        [HarmonyPrefix, HarmonyPatch(typeof(StructureManager), nameof(StructureManager.ConvertFromUpgrade))]
        private static bool ConvertFromUpgrade() => !Guest && !Applying;

        [HarmonyPrefix, HarmonyPatch(typeof(Structures_PlacementRegion), nameof(Structures_PlacementRegion.AddStructureToGrid),
            typeof(StructuresData), typeof(Vector2Int), typeof(bool))]
        private static void AddStructureToGrid(StructuresData structure, ref bool upgrade) => upgrade |= Sync?.IsUpgradeSite(structure) == true;

        // ---------------- LOADING ----------------

        // The methods only start working when their coroutine is started, which every caller does at once.
        [HarmonyPostfix, HarmonyPatch(typeof(LocationManager), nameof(LocationManager.PlaceStructures))]
        private static void PlaceStructures(LocationManager __instance) => Sync?.OnPlaceStructures(__instance);

        [HarmonyPostfix, HarmonyPatch(typeof(DLCShrineRoomLocationManager), nameof(DLCShrineRoomLocationManager.PlaceStructures))]
        private static void PlaceShrineRoomStructures(LocationManager __instance) => Sync?.OnPlaceStructures(__instance);

        // The partner may remove a structure while its prefab is still loading.
        [HarmonyPrefix, HarmonyPatch(typeof(LocationManager), nameof(LocationManager.PlaceStructure))]
        private static bool PlaceStructure_Begin(StructuresData structure, GameObject g, ref GameObject __result)
        {
            Sync?.BeginPlaceStructure();
            if (!structure.Destroyed || Plugin.Runtime?.Session?.IsActive != true ||
                StructureManager.StructuresDataAtLocation(structure.Location).Contains(structure)) return true;
            UnityEngine.Object.Destroy(g);
            __result = null;
            return false;
        }

        [HarmonyFinalizer, HarmonyPatch(typeof(LocationManager), nameof(LocationManager.PlaceStructure))]
        private static void PlaceStructure_End() => Sync?.EndPlaceStructure();

        [HarmonyPrefix, HarmonyPatch(typeof(LocationManager), "CheckExistingStructure")]
        private static void CheckExistingStructure_Begin()
        {
            if (Sync != null) Sync.CreatingSceneRecord = true;
        }

        [HarmonyFinalizer, HarmonyPatch(typeof(LocationManager), "CheckExistingStructure")]
        private static void CheckExistingStructure_End()
        {
            if (Sync != null) Sync.CreatingSceneRecord = false;
        }

        // ---------------- BUILDING GRID ----------------

        [HarmonyPrefix, HarmonyPatch(typeof(PlacementRegion), "Build")]
        private static void Build_Begin(bool Free)
        {
            if (Sync != null) Sync.PayingForBuilding = !Free;
        }

        [HarmonyFinalizer, HarmonyPatch(typeof(PlacementRegion), "Build")]
        private static void Build_End()
        {
            if (Sync != null) Sync.PayingForBuilding = false;
        }

        [HarmonyPrefix, HarmonyPatch(typeof(PlacementRegion), "DoUpgradeRoutine")]
        private static bool Upgrade_Begin()
        {
            if (Sync == null) return true;
            if (!Sync.AllowUpgrade()) return false;
            Sync.PayingForBuilding = true;
            return true;
        }

        [HarmonyFinalizer, HarmonyPatch(typeof(PlacementRegion), "DoUpgradeRoutine")]
        private static void Upgrade_End()
        {
            if (Sync != null) Sync.PayingForBuilding = false;
        }

        [HarmonyPrefix, HarmonyPatch(typeof(PlacementRegion), "DestroyBuilding", new Type[0])]
        private static void Demolish_Begin()
        {
            if (Sync != null) Sync.Demolishing = true;
        }

        [HarmonyFinalizer, HarmonyPatch(typeof(PlacementRegion), "DestroyBuilding", new Type[0])]
        private static void Demolish_End()
        {
            if (Sync != null) Sync.Demolishing = false;
        }

        // Moving, upgrading and demolishing all start from this.
        [HarmonyPostfix, HarmonyPatch(typeof(PlacementRegion), nameof(PlacementRegion.GetHoveredStructure))]
        private static void GetHoveredStructure(ref Structure __result)
        {
            if (__result != null && Sync?.IsTakenByPartner(__result) == true) __result = null;
        }

        private static bool _buyingLand;

        [HarmonyPrefix, HarmonyPatch(typeof(Interaction_PurchaseLand), "UpdateLandRegion")]
        private static void UpdateLandRegion_Begin() => _buyingLand = true;

        [HarmonyFinalizer, HarmonyPatch(typeof(Interaction_PurchaseLand), "UpdateLandRegion")]
        private static void UpdateLandRegion_End()
        {
            _buyingLand = false;
            Sync?.OnLandShown();
        }

        // ---------------- SHARED WORK ----------------

        [HarmonyPrefix, HarmonyPatch(typeof(Structures_Tree), nameof(Structures_Tree.TreeHit))]
        private static bool TreeHit(Structures_Tree __instance, float treeDamage) => Sync?.OnHit(__instance, treeDamage) ?? true;

        [HarmonyPostfix, HarmonyPatch(typeof(Structures_Tree), nameof(Structures_Tree.TreeHit))]
        private static void TreeHit_After(Structures_Tree __instance) => Sync?.OnWorked(__instance);

        [HarmonyPrefix, HarmonyPatch(typeof(Structures_BerryBush), nameof(Structures_BerryBush.PickBerries))]
        private static bool PickBerries(Structures_BerryBush __instance, float berryDamage) => Sync?.OnHit(__instance, berryDamage) ?? true;

        [HarmonyPostfix, HarmonyPatch(typeof(Structures_BerryBush), nameof(Structures_BerryBush.PickBerries))]
        private static void PickBerries_After(Structures_BerryBush __instance) => Sync?.OnWorked(__instance);

        [HarmonyPrefix, HarmonyPatch(typeof(Structures_Rubble), nameof(Structures_Rubble.RemovalProgress), MethodType.Setter)]
        private static bool Mine(Structures_Rubble __instance, float value) => Sync?.OnHit(__instance, value - __instance.Data.Progress) ?? true;

        [HarmonyPostfix, HarmonyPatch(typeof(Structures_Rubble), nameof(Structures_Rubble.RemovalProgress), MethodType.Setter)]
        private static void Mine_After(Structures_Rubble __instance) => Sync?.OnWorked(__instance);

        [HarmonyPrefix, HarmonyPatch(typeof(Structures_Waste), nameof(Structures_Waste.RemovalProgress), MethodType.Setter)]
        private static bool Clean(Structures_Waste __instance, float value) => Sync?.OnHit(__instance, value - __instance.Data.Progress) ?? true;

        [HarmonyPostfix, HarmonyPatch(typeof(Structures_Waste), nameof(Structures_Waste.RemovalProgress), MethodType.Setter)]
        private static void Clean_After(Structures_Waste __instance) => Sync?.OnWorked(__instance);

        [HarmonyPrefix, HarmonyPatch(typeof(Structures_BuildSite), nameof(Structures_BuildSite.BuildProgress), MethodType.Setter)]
        private static bool Hammer(Structures_BuildSite __instance, float value) => Sync?.OnHit(__instance, value - __instance.Data.Progress) ?? true;

        [HarmonyPrefix, HarmonyPatch(typeof(Structures_BuildSiteProject), nameof(Structures_BuildSiteProject.BuildProgress), MethodType.Setter)]
        private static bool HammerProject(Structures_BuildSiteProject __instance, float value) =>
            Sync?.OnHit(__instance, value - __instance.Data.Progress) ?? true;

        [HarmonyPrefix, HarmonyPatch(typeof(Interaction_PlayerBuild), nameof(Interaction_PlayerBuild.OnSecondaryInteract))]
        private static bool CancelBuildSite(Interaction_PlayerBuild __instance, StateMachine state) => Sync?.OnCancelBuildSite(__instance, state) ?? true;

        [HarmonyPrefix, HarmonyPatch(typeof(Interaction_PlayerClearRubble), "SimpleSpineAnimator_OnSpineEvent")]
        private static bool MineShrineRubble(Interaction_PlayerClearRubble __instance, string EventName) =>
            Sync?.OnMineShrineRubble(__instance, EventName) ?? true;

        [HarmonyPostfix, HarmonyPatch(typeof(Interaction_PlayerClearRubble), "SimpleSpineAnimator_OnSpineEvent")]
        private static void MineShrineRubble_After(Interaction_PlayerClearRubble __instance) => Sync?.OnShrineRubbleBroken(__instance.rubble);

        // ---------------- NEW LAND AND FENCES ----------------

        // Fills a place on the first visit. Whoever gets there first does it, and the partner receives the result.
        [HarmonyPrefix, HarmonyPatch(typeof(StructureManager), nameof(StructureManager.PlaceRubble), typeof(FollowerLocation),
            typeof(List<PlacementRegion.ResourcesAndCount>), typeof(Structures_PlacementRegion), typeof(PolygonCollider2D))]
        // Rooms of a crusade are not part of the cult: nobody sends them, and both games fill them with the same dice.
        private static bool PlaceRubble() => !Guest || _buyingLand || MMBiomeGeneration.BiomeGenerator.Instance != null || Sync?.PartnerAtSameLocation != true;

        // A closed fence clears what stands inside and returns its materials. With both players at the base that must
        // happen once. The native method first finds the enclosure and then asks for its tiles again to clear them.
        private static bool _checkingFence, _clearingRanch;

        [HarmonyPrefix, HarmonyPatch(typeof(Interaction_Ranch), nameof(Interaction_Ranch.CheckValidEnclosure), typeof(StructuresData))]
        private static void CheckEnclosure_Begin() => _checkingFence = true;

        [HarmonyPostfix, HarmonyPatch(typeof(Structures_Ranch), nameof(Structures_Ranch.HasValidEnclosure))]
        private static void HasValidEnclosure() => _clearingRanch = _checkingFence;

        [HarmonyFinalizer, HarmonyPatch(typeof(Interaction_Ranch), nameof(Interaction_Ranch.CheckValidEnclosure), typeof(StructuresData))]
        private static void CheckEnclosure_End() => _checkingFence = _clearingRanch = false;

        [HarmonyPostfix, HarmonyPatch(typeof(Structures_Ranch), nameof(Structures_Ranch.GetRanchingTiles))]
        private static void GetRanchingTiles(List<PlacementRegion.TileGridTile> __result)
        {
            if (!_clearingRanch || !Guest || !Sync.PartnerAtBase) return;
            List<StructureBrain.TYPES> spared = StructureManager.IndestructibleByRanchStructures;
            spared.AddRange(StructureManager.OnlyPlaceableInRanch);
            __result.RemoveAll(tile => tile.ObjectOnTile != StructureBrain.TYPES.NONE && !spared.Contains(tile.ObjectOnTile));
        }

        // A follower working through a queue would change it under the player who is editing it.
        [HarmonyPatch]
        private static class FollowerQueues
        {
            [HarmonyTargetMethods]
            private static IEnumerable<MethodBase> Targets()
            {
                yield return AccessTools.Method(typeof(FollowerTask_Cook), "TaskTick");
                yield return AccessTools.Method(typeof(FollowerTask_Brew), "TaskTick");
                yield return AccessTools.Method(typeof(FollowerTask_Refinery), "TaskTick");
            }

            [HarmonyPrefix]
            private static bool Before(FollowerTask __instance) => Sync?.IsQueueOpen(__instance) != true;
        }

        // Quests count a structure where it was built or removed. The count itself is shared.
        [HarmonyPatch]
        private static class QuestCounts
        {
            [HarmonyTargetMethods]
            private static IEnumerable<MethodBase> Targets()
            {
                yield return AccessTools.Method(typeof(Objectives_PlaceStructure), "OnStructureAdded");
                yield return AccessTools.Method(typeof(Objectives_BuildStructure), "OnStructureAdded");
                yield return AccessTools.Method(typeof(Objectives_BuildWinterDecorations), "OnStructureAdded");
                yield return AccessTools.Method(typeof(Objectives_RemoveStructure), "StructureRemoved");
            }

            [HarmonyPrefix]
            private static bool Before() => !Applying;
        }

        // What the cult brings forth by itself: weeds, saplings, ice, waste, droppings, bodies.
        [HarmonyPatch]
        private static class Growth
        {
            [HarmonyTargetMethods]
            private static IEnumerable<MethodBase> Targets()
            {
                Type[] everywhere = { typeof(FollowerLocation), typeof(List<Structures_PlacementRegion>) };
                yield return AccessTools.Method(typeof(StructureManager), nameof(StructureManager.UpdateWeeds));
                yield return AccessTools.Method(typeof(StructureManager), nameof(StructureManager.PlantSaplings), everywhere);
                yield return AccessTools.Method(typeof(StructureManager), nameof(StructureManager.PlaceIceBlock), everywhere);
                yield return AccessTools.Method(typeof(StructureManager), nameof(StructureManager.PlaceRotRubble), everywhere);
                yield return AccessTools.Method(typeof(StructureManager), nameof(StructureManager.PlaceSnowDrift), everywhere);
                yield return AccessTools.Method(typeof(Structures_Furnace), nameof(Structures_Furnace.SpawnWaste));
                yield return AccessTools.Method(typeof(Structures_Ranch), nameof(Structures_Ranch.AnimalPooped));
                yield return AccessTools.Method(typeof(Interaction_Ranchable), nameof(Interaction_Ranchable.CheckIfItsTimeToDie));
                yield return AccessTools.Method(typeof(DeadWorshipper), "PlaceRubble");
                yield return AccessTools.Method(typeof(Meal), "SetTargetFollower");
            }

            [HarmonyPrefix]
            private static bool Before() => !Guest;
        }
    }
}
