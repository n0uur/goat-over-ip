using System;
using GoatOverIP.Core.Net;
using GoatOverIP.Plugin.Runtime;
using HarmonyLib;
using Lamb.UI;
using Lamb.UI.DeathScreen;
using MMTools;
using UnityEngine;

namespace GoatOverIP.Plugin.Patches
{
    [HarmonyPatch]
    public static class StoryPatches
    {
        private static StorySyncService Story =>
            Plugin.Runtime != null && Plugin.Runtime.Session.IsActive ? Plugin.Runtime.StorySync : null;

        // ---------------- CHOICES ----------------

        [HarmonyPostfix]
        [HarmonyPatch(typeof(ChoiceIndicator), nameof(ChoiceIndicator.Show), typeof(string), typeof(string), typeof(string), typeof(string),
            typeof(Action), typeof(Action), typeof(Vector3), typeof(bool), typeof(bool), typeof(bool))]
        private static void Choice_Show_Postfix(ChoiceIndicator __instance, string choice1Term, string choice1SubtitleTerm, string choice2Term,
            string choice2SubtitleTerm, Vector3 worldPosition) =>
            Story?.OnChoiceShown(__instance, choice1Term, choice1SubtitleTerm, choice2Term, choice2SubtitleTerm, worldPosition);

        [HarmonyPrefix]
        [HarmonyPatch(typeof(ChoiceIndicator), "OnOptionClicked")]
        private static bool Choice_Clicked_Prefix(ChoiceIndicator __instance, ChoiceIndicator.ChoiceOption choiceOption) =>
            Story?.BeforeChoice(__instance, choiceOption) ?? true;

        // ---------------- SCENE CHANGES ----------------

        [HarmonyPrefix]
        [HarmonyPatch(typeof(MMTransition), nameof(MMTransition.Play), typeof(MMTransition.TransitionType), typeof(MMTransition.Effect), typeof(string),
            typeof(float), typeof(string), typeof(Action), typeof(Action))]
        private static bool Transition_Play_Prefix(MMTransition.TransitionType transitionType, MMTransition.Effect effect, string SceneToLoad,
            float Duration, string Title, Action CallBack, Action OnSceneLoadedCallBack) =>
            Story?.BeforeTransition(transitionType, effect, SceneToLoad, Duration, Title, CallBack, OnSceneLoadedCallBack) ?? true;

        [HarmonyPostfix]
        [HarmonyPatch(typeof(GameManager), nameof(GameManager.NewRun))]
        private static void NewRun_Postfix(string PlaceName, FollowerLocation location) => Story?.OnNewRun(PlaceName, location);

        [HarmonyPrefix]
        [HarmonyPatch(typeof(GameManager), nameof(GameManager.ToShip))]
        private static void ToShip_Prefix() => Story?.BeginToShip();

        [HarmonyFinalizer]
        [HarmonyPatch(typeof(GameManager), nameof(GameManager.ToShip))]
        private static void ToShip_Finalizer() => Plugin.Runtime?.StorySync?.EndToShip();

        [HarmonyPrefix]
        [HarmonyPatch(typeof(Credits), "LoadOverworld")]
        private static void LoadOverworld_Prefix() => Story?.BeforeLeavingCredits();

        // ---------------- END OF A RUN ----------------

        [HarmonyPrefix]
        [HarmonyPatch(typeof(UIManager), nameof(UIManager.ShowDeathScreenOverlay), typeof(UIDeathScreenOverlayController.Results))]
        private static bool ShowResults_Prefix(ref UIDeathScreenOverlayController __result) => UseOpenResults(ref __result);

        [HarmonyPrefix]
        [HarmonyPatch(typeof(UIManager), nameof(UIManager.ShowDeathScreenOverlay), typeof(UIDeathScreenOverlayController.Results), typeof(int))]
        private static bool ShowResultsLevels_Prefix(ref UIDeathScreenOverlayController __result) => UseOpenResults(ref __result);

        private static bool UseOpenResults(ref UIDeathScreenOverlayController result)
        {
            UIDeathScreenOverlayController open = Story != null ? StorySyncService.OpenResults : null;
            if (open == null) return true;
            result = open;
            return false;
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(UIDeathScreenOverlayController), nameof(UIDeathScreenOverlayController.Show),
            typeof(UIDeathScreenOverlayController.Results), typeof(int), typeof(bool))]
        private static void Results_Show_Postfix(UIDeathScreenOverlayController.Results result, int levels) => Story?.OnResultsShown(result, levels);

        [HarmonyPrefix]
        [HarmonyPatch(typeof(UIDeathScreenOverlayController), "DoHide")]
        private static void Results_DoHide_Prefix() => Story?.OnResultsClosing();

        [HarmonyPrefix]
        [HarmonyPatch(typeof(DeathCatRoomManager), nameof(DeathCatRoomManager.Play))]
        private static void DeathCatRoom_Prefix() => Story?.OnRoomPlayed(StoryRoom.DeathCat);

        [HarmonyPrefix]
        [HarmonyPatch(typeof(MysticShopKeeperManager), nameof(MysticShopKeeperManager.Play))]
        private static void MysticRoom_Prefix() => Story?.OnRoomPlayed(StoryRoom.MysticSeller);

        [HarmonyPrefix]
        [HarmonyPatch(typeof(YngyaRoomManager), nameof(YngyaRoomManager.Play))]
        private static void YngyaRoom_Prefix() => Story?.OnRoomPlayed(StoryRoom.Yngya);

        // Permadeath deletes the current slot. For a client that slot holds their own unrelated cult.
        [HarmonyPrefix]
        [HarmonyPatch(typeof(SaveAndLoad), nameof(SaveAndLoad.DeleteSaveSlot))]
        private static bool DeleteSaveSlot_Prefix() => Plugin.Runtime?.Session?.IsClient != true && Plugin.Runtime?.SaveSync?.IsTemporaryCult != true;
    }
}
