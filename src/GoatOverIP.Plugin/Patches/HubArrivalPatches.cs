using System;
using System.Collections.Generic;
using System.Reflection;
using GoatOverIP.Plugin.Runtime;
using HarmonyLib;
using MMBiomeGeneration;
using UnityEngine;

namespace GoatOverIP.Plugin.Patches
{
    [HarmonyPatch]
    internal static class HubArrivalPatches
    {
        [HarmonyPatch]
        private static class Walk
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                yield return AccessTools.EnumeratorMoveNext(AccessTools.Method(typeof(HubManager), "DelayPlayerGoToAndStop"));
                yield return AccessTools.EnumeratorMoveNext(AccessTools.Method(typeof(BiomeGenerator), "PlayersFirstEnterRoomDelayedGotoAndStop"));
            }

            private static void Prefix() => HubArrival.Begin();
            private static void Finalizer() => HubArrival.End();
        }

        [HarmonyPrefix, HarmonyPatch(typeof(PlayerFarming), nameof(PlayerFarming.GoToAndStop), typeof(Vector3), typeof(GameObject), typeof(bool), typeof(bool),
            typeof(Action), typeof(float), typeof(bool), typeof(Action), typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(Vector3?))]
        private static bool GoToAndStop(PlayerFarming __instance, ref Action __4) => HubArrival.MayWalk(__instance, ref __4);

        [HarmonyPostfix, HarmonyPatch(typeof(PlayerFarming), nameof(PlayerFarming.PositionAllPlayers))]
        private static void PositionAllPlayers() => HubArrival.AfterPlacing();
    }
}
