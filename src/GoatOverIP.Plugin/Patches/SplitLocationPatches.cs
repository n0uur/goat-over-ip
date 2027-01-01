using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using GoatOverIP.Core.Net;
using GoatOverIP.Core.Session;
using GoatOverIP.Plugin.Runtime;
using HarmonyLib;
using Lamb.UI;
using Lamb.UI.AltarMenu;
using Lamb.UI.FollowerSelect;
using Lamb.UI.SermonWheelOverlay;
using UnityEngine;

namespace GoatOverIP.Plugin.Patches
{
    [HarmonyPatch]
    public static class SplitLocationPatches
    {
        private static CeremonySync Ceremonies =>
            Plugin.Runtime != null && Plugin.Runtime.Session.IsActive && Plugin.Runtime.Session.Phase == ConnectionPhase.InGame
                ? Plugin.Runtime.SplitLocationSync?.Ceremonies
                : null;

        // ---------------- DOORS AND TELEPORTERS ----------------

        // The partner's avatar walking through a door must not move this player.
        internal static bool LocalMayEnter(GameObject visitor)
        {
            if (Plugin.Runtime == null || !Plugin.Runtime.Session.IsActive || visitor == null) return true;
            PlayerFarming player = visitor.GetComponentInParent<PlayerFarming>();
            return player == null || !Plugin.Runtime.RemotePlayers.IsRemotePlayer(player);
        }

        [HarmonyPatch]
        private static class PrivateDoorPatch
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                foreach (Type type in new[]
                {
                    typeof(EnterBuilding), typeof(DLCOpenMountainMap), typeof(ChangeLocation), typeof(GraveyardDoor), typeof(NextBiome), typeof(YngyaBossDoor)
                }) yield return AccessTools.DeclaredMethod(type, "OnTriggerEnter2D");
            }

            private static bool Prefix(Collider2D __0) => __0 == null || LocalMayEnter(__0.gameObject);
        }

        [HarmonyPrefix, HarmonyPriority(Priority.Low)]
        [HarmonyPatch(typeof(EnterBuilding), "OnTriggerEnter2D")]
        private static bool TempleDoor(EnterBuilding __instance, Collider2D collision, bool ____doorInitialized, bool ____triggered, bool __runOriginal)
        {
            if (!__runOriginal || __instance.Destination != FollowerLocation.Church || collision == null || !____doorInitialized || ____triggered) return true;
            PlayerFarming player = collision.GetComponent<PlayerFarming>();
            // Native ignores these visits itself.
            if (player == null || player.state.CURRENT_STATE == StateMachine.State.InActive || PlayerFarming.IsAnyPlayerCarryingBody()) return true;
            return Plugin.Runtime?.SplitLocationSync?.BeforeTempleDoor(__instance, collision) ?? true;
        }

        [HarmonyPatch]
        private static class PrivateChainDoorPatch
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                yield return AccessTools.DeclaredMethod(typeof(BaseChainDoor), "OnCollisionEnter2D");
                yield return AccessTools.DeclaredMethod(typeof(DoorRoomChainDoor), "OnCollisionEnter2D");
            }

            private static bool Prefix(Collision2D __0) => __0 == null || LocalMayEnter(__0.gameObject);
        }

        // Every time the cult is loaded the Lamb rises from the circle, back from a crusade. A guest who joins would see that first,
        // although the host's Lamb has been here all along, and then the Lamb summoning the Goat.
        [HarmonyPrefix, HarmonyPatch(typeof(Interaction_BaseTeleporter), nameof(Interaction_BaseTeleporter.TeleportIn))]
        private static bool TeleportIn(Interaction_BaseTeleporter __instance)
        {
            MultiplayerRuntime runtime = Plugin.Runtime;
            if (runtime?.SaveSync == null || !runtime.SaveSync.JoinsAtHome) return HomeComing.BeforeTeleportIn(__instance);
            runtime.SaveSync.JoinsAtHome = false;
            if (!runtime.Session.IsClient) return true;
            __instance.StartCoroutine(AppearAtHome());
            return false;
        }

        [HarmonyPrefix, HarmonyPatch(typeof(Interaction_BaseTeleporter), "SpawnPlayerIE")]
        private static bool SpawnPlayerIE(PlayerFarming playerFarming, ref IEnumerator __result) => HomeComing.BeforeArrival(playerFarming, ref __result);

        [HarmonyPostfix, HarmonyPatch(typeof(Interaction_BaseTeleporter), "HandleAnimationStateEvent")]
        private static void Burst(Interaction_BaseTeleporter __instance, Spine.Event e)
        {
            if (e.Data.Name == "warp-in-burst_start") HomeComing.AfterBurst(__instance);
        }

        // What the native routine leaves behind, without the show and the questions, which are the host's.
        private static IEnumerator AppearAtHome()
        {
            ObjectPool.CreatePool(FollowerManager.RecruitPrefab, 3);
            yield return new WaitForEndOfFrame();
            foreach (PlayerFarming player in PlayerFarming.players) player.state.CURRENT_STATE = StateMachine.State.Idle;
            if (PlayerFarming.Instance != null) GameManager.GetInstance().CameraSnapToPosition(PlayerFarming.Instance.transform.position);
            GameManager.GetInstance().AddPlayerToCamera();
            HUD_Manager.Instance.Show(0);
            if (CompanionBaseArea.AllCompanions.Count == 0) CompanionBaseArea.SpawnCompanionGhosts();
            Interaction_BaseTeleporter.OnPlayerTeleportedIn?.Invoke();
        }

        // Remote avatar never triggers local Base Teleporter.
        [HarmonyPrefix]
        [HarmonyPatch(typeof(Interaction_BaseTeleporter), nameof(Interaction_BaseTeleporter.OnInteract))]
        private static bool BaseTeleporter_OnInteract_Prefix(StateMachine state) => state == null || LocalMayEnter(state.gameObject);

        // ---------------- TEMPLE CEREMONIES ----------------

        [HarmonyPrefix]
        [HarmonyPatch(typeof(Interaction_TempleAltar), nameof(Interaction_TempleAltar.OnInteract))]
        private static bool TempleAltar_OnInteract_Prefix(Interaction_TempleAltar __instance, StateMachine state) =>
            Ceremonies?.BeforeAltar(__instance, state) ?? true;

        [HarmonyPrefix]
        [HarmonyPatch(typeof(Interaction_TempleAltar), "DoSermon")]
        private static bool DoSermon_Prefix() => !(Ceremonies?.Request(CeremonyKind.Sermon, UpgradeSystem.Type.Count) ?? false);

        [HarmonyPrefix]
        [HarmonyPatch(typeof(Interaction_TempleAltar), nameof(Interaction_TempleAltar.PerformRitual))]
        private static bool PerformRitual_Prefix(UpgradeSystem.Type RitualType) => !(Ceremonies?.Request(CeremonyKind.Ritual, RitualType) ?? false);

        [HarmonyPrefix]
        [HarmonyPatch(typeof(DoctrineController), "Play")]
        private static bool Doctrine_Prefix() => !(Ceremonies?.Request(CeremonyKind.Doctrine, UpgradeSystem.Type.Count) ?? false);

        [HarmonyPrefix]
        [HarmonyPatch(typeof(DoctrineController), "PlayCrystalDoctrine")]
        private static bool CrystalDoctrine_Prefix() => !(Ceremonies?.Request(CeremonyKind.CrystalDoctrine, UpgradeSystem.Type.Count) ?? false);

        // Menus the host opens while performing for the client.
        [HarmonyPostfix]
        [HarmonyPatch(typeof(UIManager), nameof(UIManager.ShowAltarMenu))]
        private static void ShowAltarMenu_Postfix(UIAltarMenuController __result) => Ceremonies?.OnAltarMenu(__result);

        [HarmonyPostfix]
        [HarmonyPatch(typeof(UIManager), nameof(UIManager.ShowPlayerUpgradeTree))]
        private static void ShowPlayerUpgradeTree_Postfix(UIUpgradePlayerTreeMenuController __result) => Ceremonies?.OnUpgradeMenu(__result);

        [HarmonyPostfix]
        [HarmonyPatch(typeof(UIFollowerSelectMenuController), nameof(UIFollowerSelectMenuController.Show), typeof(List<FollowerSelectEntry>), typeof(bool),
            typeof(UpgradeSystem.Type), typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(bool))]
        private static void FollowerSelect_Show_Postfix(UIFollowerSelectMenuController __instance, UpgradeSystem.Type followerSelectionType, bool cancellable) =>
            Ceremonies?.OnFollowerMenu(__instance, followerSelectionType, cancellable);

        [HarmonyPostfix]
        [HarmonyPatch(typeof(UISermonWheelController), nameof(UISermonWheelController.Show), typeof(InventoryItem.ITEM_TYPE), typeof(bool))]
        private static void SermonWheel_Show_Postfix(UISermonWheelController __instance, InventoryItem.ITEM_TYPE currency) =>
            Ceremonies?.OnSermonWheel(__instance, currency);

        // What the watching player sees and hears.
        [HarmonyPostfix]
        [HarmonyPatch(typeof(FollowerManager), nameof(FollowerManager.SpawnCopyFollower), typeof(Follower), typeof(FollowerInfo), typeof(Vector3),
            typeof(Transform), typeof(FollowerLocation))]
        private static void SpawnCopyFollower_Postfix(FollowerManager.SpawnedFollower __result, FollowerInfo followerInfo, FollowerLocation location) =>
            Ceremonies?.OnCopySpawned(__result, followerInfo, location);

        [HarmonyPostfix]
        [HarmonyPatch(typeof(FaithBarFake), nameof(FaithBarFake.Play))]
        private static void FaithBar_Postfix(float faithAmount) => Ceremonies?.OnFaithBar(faithAmount);

        // The bar is loaded first, and has just been set to the faith of this machine.
        [HarmonyPrefix]
        [HarmonyPatch(typeof(FaithBarFake), "SequenceIE")]
        private static void FaithBar_Begins(BarController ___barController)
        {
            if (CeremonySync.FaithFrom is float from && !FollowerBrainStats.BrainWashed) ___barController.SetBarSize(from / 85f, false, true);
            CeremonySync.FaithFrom = null;
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(AudioManager), nameof(AudioManager.PlayOneShot), typeof(string))]
        private static void PlayOneShot_Postfix(string soundPath) => Ceremonies?.OnSound(soundPath);

        [HarmonyPostfix]
        [HarmonyPatch(typeof(AudioManager), nameof(AudioManager.PlayOneShot), typeof(string), typeof(Vector3))]
        private static void PlayOneShotAt_Postfix(string soundPath) => Ceremonies?.OnSound(soundPath);

        [HarmonyPostfix]
        [HarmonyPatch(typeof(AudioManager), nameof(AudioManager.PlayOneShot), typeof(string), typeof(GameObject))]
        private static void PlayOneShotOn_Postfix(string soundPath) => Ceremonies?.OnSound(soundPath);
    }
}
