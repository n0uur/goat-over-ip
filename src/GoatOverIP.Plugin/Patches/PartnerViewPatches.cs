using System.Collections.Generic;
using System.Reflection;
using GoatOverIP.Plugin.Runtime;
using HarmonyLib;
using Lamb.UI;
using UnityEngine;

namespace GoatOverIP.Plugin.Patches
{
    // Everything the fishing spot does runs as if this player were the only one. See FishingAlone.
    [HarmonyPatch]
    internal static class FishingPatches
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (string name in new[] { "Update", nameof(Interaction_Fishing.OnInteract) })
                yield return AccessTools.Method(typeof(Interaction_Fishing), name);
            foreach (string routine in new[] { "WaitForPlayersToArriveIE", "BeganFishingIE", "CastLineIE", "FishCaughtIE", "NoCatch" })
                yield return AccessTools.EnumeratorMoveNext(AccessTools.Method(typeof(Interaction_Fishing), routine));
            yield return AccessTools.Method(typeof(Fishable), "Update");
        }

        private static void Prefix(out FishingAlone.Company __state) => __state = FishingAlone.Begin();
        private static void Finalizer(FishingAlone.Company __state) => FishingAlone.End(__state);
    }

    [HarmonyPatch]
    internal static class PartnerViewPatches
    {
        private static PartnerViews Views => Plugin.Runtime?.Views;

        // The partner coming or going is nothing to somebody who fishes alone.
        [HarmonyPrefix, HarmonyPatch(typeof(Interaction_Fishing), "OnPlayerLeft")]
        private static bool KeepFishing() => Plugin.Runtime?.Session?.IsActive != true;

        [HarmonyPrefix, HarmonyPatch(typeof(PlayerFarming), nameof(PlayerFarming.GoToAndStop), typeof(Vector3), typeof(GameObject), typeof(bool), typeof(bool),
            typeof(System.Action), typeof(float), typeof(bool), typeof(System.Action), typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(Vector3?))]
        private static void StandBeside(PlayerFarming __instance, ref Vector3 TargetPosition)
        {
            // Where the game puts the second player.
            if (FishingAlone.Active && !__instance.isLamb) TargetPosition += Vector3.right * 1.5f;
        }

        [HarmonyPostfix, HarmonyPatch(typeof(HUD_Manager), nameof(HUD_Manager.SetFightingTarget))]
        private static void FightBegan(HUD_Manager.FightingTarget target) => Views?.OnFight(target);

        [HarmonyPostfix, HarmonyPatch(typeof(HUD_Manager), nameof(HUD_Manager.ClearFightingTarget))]
        private static void FightOver() => Views?.OnFight(null);

        [HarmonyPostfix, HarmonyPatch(typeof(HUD_Manager), nameof(HUD_Manager.SetLightningTarget))]
        private static void LightningNears(SeasonsManager.LightningTarget target) => Views?.OnLightning(target);

        [HarmonyPostfix, HarmonyPatch(typeof(HUD_Manager), nameof(HUD_Manager.ClearLightningTarget))]
        private static void LightningOver() => Views?.OnLightning(null);

        [HarmonyTranspiler, HarmonyPatch(typeof(HUD_Manager), "LateUpdate")]
        private static IEnumerable<CodeInstruction> Pointers(IEnumerable<CodeInstruction> code)
        {
            MethodInfo item = AccessTools.PropertyGetter(typeof(List<PlayerFarming>), "Item");
            int found = 0;
            foreach (CodeInstruction line in code)
            {
                if (line.Calls(item))
                {
                    found++;
                    line.opcode = System.Reflection.Emit.OpCodes.Call;
                    line.operand = AccessTools.Method(typeof(PartnerViews), nameof(PartnerViews.Nearby));
                }
                yield return line;
            }
            if (found == 0) throw new System.MissingMethodException("HUD_Manager.LateUpdate no longer looks at the first player");
        }

        [HarmonyPostfix, HarmonyPatch(typeof(Interaction_MysticShop), "OnEnable")]
        private static void MysticShop(Interaction_MysticShop __instance) => Views?.Watch(__instance);

        [HarmonyPostfix, HarmonyPatch(typeof(SoulCustomTarget), nameof(SoulCustomTarget.Create), typeof(GameObject), typeof(Vector3), typeof(Color), typeof(System.Action),
            typeof(float), typeof(float), typeof(bool), typeof(bool), typeof(bool), typeof(string), typeof(string), typeof(bool))]
        private static void Orb(GameObject __0, Vector3 __1, Color __2, float __4, float __5) => Views?.OnOrb(__0, __1, __2, __4, __5);

        [HarmonyPostfix, HarmonyPatch(typeof(FoundItemPickUp), "CreateMenuWeapon")]
        private static void Found(FoundItemPickUp __instance) => Views?.OnFound(__instance, InventoryItem.ITEM_TYPE.NONE, null);

        [HarmonyPostfix, HarmonyPatch(typeof(FoundItemPickUp), "CreateMenuItem")]
        private static void FoundItem(FoundItemPickUp __instance, InventoryItem.ITEM_TYPE ___itemType) => Views?.OnFound(__instance, ___itemType, null);

        [HarmonyPostfix, HarmonyPatch(typeof(FoundItemPickUp), "CreateMenuFollowerSkin")]
        private static void FoundSkin(FoundItemPickUp __instance, string ___PickedSkin) => Views?.OnFound(__instance, InventoryItem.ITEM_TYPE.NONE, ___PickedSkin);

        // A guest may know of a follower's job at a station before the station itself is there. Asking what the job is must not fail:
        // the follower, and every message about followers, would be stuck.
        [HarmonyPrefix, HarmonyPatch(typeof(FollowerTask_ResourceStation), nameof(FollowerTask_ResourceStation.Type), MethodType.Getter)]
        private static bool JobType(int ____resourceStationID, ref Structures_LumberjackStation ____resourceStation, ref FollowerTaskType __result)
        {
            if (HasStation(____resourceStationID, ref ____resourceStation)) return true;
            __result = FollowerTaskType.ChopTrees;
            return false;
        }

        [HarmonyPrefix, HarmonyPatch(typeof(FollowerTask_ResourceStation), nameof(FollowerTask_ResourceStation.Location), MethodType.Getter)]
        private static bool JobLocation(int ____resourceStationID, ref Structures_LumberjackStation ____resourceStation, ref FollowerLocation __result)
        {
            if (HasStation(____resourceStationID, ref ____resourceStation)) return true;
            __result = FollowerLocation.Base;
            return false;
        }

        private static bool HasStation(int id, ref Structures_LumberjackStation station)
        {
            if (station?.Data != null) return true;
            station = StructureManager.GetStructureByID<Structures_LumberjackStation>(id);
            return station?.Data != null;
        }
    }
}
