using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using GoatOverIP.Plugin.Runtime;
using HarmonyLib;
using Lamb.UI;
using Lamb.UI.Menus.DoctrineChoicesMenu;
using MMTools;
using src.UINavigator;
using UnityEngine;

namespace GoatOverIP.Plugin.Patches
{
    [HarmonyPatch]
    public static class CutscenePatches
    {
        private static CutsceneSyncService Sync =>
            Plugin.Runtime != null && Plugin.Runtime.Session.IsActive ? Plugin.Runtime.CutsceneSync : null;

        // ---------------- TRIGGERS ----------------

        [HarmonyPrefix]
        [HarmonyPatch(typeof(Interaction), nameof(Interaction.OnInteract), typeof(StateMachine))]
        private static void Interaction_OnInteract_Prefix(Interaction __instance) => Sync?.OnInteraction(__instance);

        [HarmonyPrefix, HarmonyPatch(typeof(Interaction_Follower), nameof(Interaction_Follower.OnInteract))]
        private static bool Rescue(Interaction_Follower __instance, StateMachine state) =>
            Sync?.BeforeRecruit(__instance, state, __instance.followerInfo) ?? true;

        [HarmonyPrefix, HarmonyPatch(typeof(Interaction_FollowerSpawn), nameof(Interaction_FollowerSpawn.OnInteract))]
        private static bool Recruit(Interaction_FollowerSpawn __instance, StateMachine state) =>
            Sync?.BeforeRecruit(__instance, state, __instance._followerInfo) ?? true;

        [HarmonyPrefix]
        [HarmonyPatch(typeof(Interaction_SimpleConversation), nameof(Interaction_SimpleConversation.OnInteract), typeof(StateMachine))]
        private static void SimpleConversation_OnInteract_Prefix(Interaction_SimpleConversation __instance, out bool __state)
        {
            __state = __instance.Spoken;
            Sync?.BeginSpeaking();
        }

        [HarmonyFinalizer]
        [HarmonyPatch(typeof(Interaction_SimpleConversation), nameof(Interaction_SimpleConversation.OnInteract), typeof(StateMachine))]
        private static void SimpleConversation_OnInteract_Finalizer() => Plugin.Runtime?.CutsceneSync?.EndSpeaking();

        [HarmonyPostfix]
        [HarmonyPatch(typeof(Interaction_SimpleConversation), nameof(Interaction_SimpleConversation.OnInteract), typeof(StateMachine))]
        private static void SimpleConversation_OnInteract_Postfix(Interaction_SimpleConversation __instance, StateMachine state, bool __state)
        {
            if (!__state && __instance.Spoken) Sync?.OnConversationSpoken(__instance, state);
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(MiniBossManager), nameof(MiniBossManager.Play))]
        private static bool MiniBossManager_Play_Prefix(MiniBossManager __instance) => Sync?.BeforeBossPlay(__instance) ?? true;

        [HarmonyPrefix]
        [HarmonyPatch(typeof(OtherMinibossManager), nameof(OtherMinibossManager.Play))]
        private static bool OtherMinibossManager_Play_Prefix(OtherMinibossManager __instance) => Sync?.BeforeBossPlay(__instance) ?? true;

        [HarmonyPrefix]
        [HarmonyPatch(typeof(DeathCatController), nameof(DeathCatController.Play))]
        private static bool DeathCatController_Play_Prefix(DeathCatController __instance) => Sync?.BeforeBossPlay(__instance) ?? true;

        [HarmonyPatch]
        private static class WalkInRitualPatch
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                foreach (System.Type type in CutsceneSyncService.WalkInRituals)
                    yield return AccessTools.DeclaredMethod(type, "OnTriggerEnter2D");
            }

            private static void Prefix(MonoBehaviour __instance, out bool __state) =>
                __state = CutsceneSyncService.RitualStarted(__instance);

            private static void Postfix(MonoBehaviour __instance, Collider2D collision, bool __state)
            {
                if (!__state && CutsceneSyncService.RitualStarted(__instance)) Sync?.OnRitualStarted(__instance, collision);
            }
        }

        [HarmonyPatch]
        private static class SharedInteractionPatch
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                foreach (System.Type type in CutsceneSyncService.SharedInteractions)
                    yield return AccessTools.DeclaredMethod(type, nameof(Interaction.OnInteract), new[] { typeof(StateMachine) });
            }

            private static void Prefix(Interaction __instance, StateMachine state) => Sync?.OnSharedInteraction(__instance, state);
        }

        // ---------------- SEQUENCES BOTH MACHINES RUN ----------------

        // Long native story coroutines. Large parts of them have no dialogue or letterbox to recognise them by.
        [HarmonyPatch]
        private static class SharedRoutinePatch
        {
            private static readonly Dictionary<System.Type, string[]> Routines = new Dictionary<System.Type, string[]>
            {
                [typeof(DeathCatController)] = new[]
                {
                    "SkipIntro", "IntroIE", "IKneelCallback", "RefuseToKneelRoutine", "DeathCatCloneTransformIE", "DeathCatBigTransformIE", "DeathCatKilledIE"
                },
                [typeof(EnemyDeathCatBoss)] = new[] { "Die" },
                [typeof(DeathCatClone)] = new[] { "DieIE" },
                [typeof(EnemyYngyaBoss)] = new[] { "IntroIE", "StruggleIE", "OnDieIE" },
                [typeof(EnemyWolfBoss)] = new[] { "DieIE" },
                [typeof(EnemyBruteBoss)] = new[] { "DieIE", "PardonExecuteChoiceIE" },
                [typeof(EnemyFrogBoss)] = new[] { "Die" },
                [typeof(EnemyWormBoss)] = new[] { "Die" },
                [typeof(EnemySpiderMonster)] = new[] { "Die" },
                [typeof(EnemyTentacleMonster)] = new[] { "Die" },
                [typeof(MiniBossManager)] = new[] { "IntroRoutine", "RevealRoutine" },
                [typeof(OtherMinibossManager)] = new[] { "IntroRoutine", "RevealRoutine" },
                [typeof(DungeonLeaderMechanics)] = CutsceneSyncService.LeaderIntros,
                [typeof(Interaction_PlayerDebuff)] = new[] { "DebuffIE" },
                [typeof(DeathCatRoomManager)] = new[] { "PlayRoutine", "ConversationCompleted" },
                [typeof(MysticShopKeeperManager)] = new[] { "PlayRoutine", "ConversationCompleted" },
                [typeof(YngyaRoomManager)] = new[] { "PlayRoutine", "ConversationCompleted" },
                [typeof(Interaction_MonsterHeart)] = new[] { "TakeHeart", "DoHeartTaken" },
                [typeof(Interaction_TeleportHome)] = new[] { "BreakDLCLock", "DoTeleportOut" },
                [typeof(Interaction_BossPortal)] = new[] { "DoTeleportOut" },
                [typeof(Interaction_FinalBossAltar)] = new[] { "IOnInteract" },
                [typeof(Interaction_MarkOfYngya)] = new[] { "ActivateYngyaMarkRoutine" },
                [typeof(Interaction_Follower)] = new[] { "FollowerChoiceIE", "ConvertIE" },
                [typeof(Interaction_FollowerSpawn)] = new[] { "PositionPlayer", "ConvertFollower" },
                [typeof(Interaction_FollowerSpawnWarriorTrio)] = new[] { "PositionPlayer", "ConvertFollowers" },
                [typeof(Interaction_RatooRescue)] = new[] { "IntroToLostRatoo", "OutroToLostRatoo", "GiveHeartRoutine" },
                [typeof(Interaction_BaalRescue)] = new[] { "IntroToLostBaal", "OutroToLostBaal", "GiveHeartRoutine" },
                [typeof(Interaction_TempleBossDoor)] = new[] { "EnterTemple" }
            };

            private static IEnumerable<MethodBase> TargetMethods()
            {
                foreach (KeyValuePair<System.Type, string[]> pair in Routines)
                    foreach (string name in pair.Value) yield return AccessTools.DeclaredMethod(pair.Key, name);
            }

            private static void Postfix(MonoBehaviour __instance, ref IEnumerator __result)
            {
                CutsceneSyncService sync = Sync;
                if (sync != null) __result = sync.WatchShared(__instance, __result);
            }
        }

        // A story boss dies on both machines; what the death counts and rewards comes from the host.
        [HarmonyPatch]
        private static class SharedDeathPatch
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                foreach (System.Type type in new[]
                {
                    typeof(EnemyDeathCatBoss), typeof(DeathCatClone), typeof(EnemyYngyaBoss), typeof(EnemyWolfBoss), typeof(EnemyBruteBoss),
                    typeof(EnemyFrogBoss), typeof(EnemyWormBoss), typeof(EnemySpiderMonster), typeof(EnemyTentacleMonster), typeof(EnemyExecutionerBoss)
                }) yield return AccessTools.DeclaredMethod(type, "OnDie");
                yield return AccessTools.DeclaredMethod(typeof(MiniBossManager), "H_OnDie");
                yield return AccessTools.DeclaredMethod(typeof(OtherMinibossManager), "H_OnDie");
            }

            private static void Prefix()
            {
                CutsceneSyncService sync = Sync;
                if (sync != null && sync.PartnerHere) sync.BeginShared();
            }
        }

        // The host's copy of a shared sequence creates the recruit, the cult data brings it here.
        [HarmonyPrefix]
        [HarmonyPatch(typeof(FollowerManager), nameof(FollowerManager.CreateNewRecruit), typeof(FollowerInfo), typeof(NotificationCentre.NotificationType))]
        private static bool CreateNewRecruit_Prefix(FollowerInfo f, NotificationCentre.NotificationType Notification)
        {
            if (Sync?.SuppressClientWorldEffects != true) return true;
            Plugin.Runtime.FollowerSync.RecruitAnnounced(f);
            NotificationCentreScreen.Play(Notification);
            return false;
        }

        // Native has announced this one here. The partner's game announces it when the recruit gets there.
        [HarmonyPatch]
        private static class LocalRecruitPatch
        {
            private static IEnumerable<MethodBase> TargetMethods() =>
                AccessTools.GetDeclaredMethods(typeof(FollowerManager)).FindAll(method => method.Name == nameof(FollowerManager.CreateNewRecruit));

            private static void Postfix() => Plugin.Runtime?.FollowerSync?.RecruitAnnounced(null);
        }

        // ---------------- DIALOGUE ----------------

        [HarmonyPostfix]
        [HarmonyPatch(typeof(MMConversation), nameof(MMConversation.Play))]
        private static void MMConversation_Play_Postfix(ConversationObject ConversationObject) => Sync?.OnDialoguePlayed(ConversationObject);

        [HarmonyPrefix]
        [HarmonyPatch(typeof(MMConversation), "HandleNextClicked")]
        private static void HandleNextClicked_Prefix() => Sync?.BeginPress();

        [HarmonyFinalizer]
        [HarmonyPatch(typeof(MMConversation), "HandleNextClicked")]
        private static void HandleNextClicked_Finalizer() => Plugin.Runtime?.CutsceneSync?.EndPress();

        [HarmonyPrefix]
        [HarmonyPatch(typeof(MMConversation), "ShowNextLine")]
        private static bool ShowNextLine_Prefix() => Sync?.BeforeNextLine() ?? true;

        [HarmonyPrefix]
        [HarmonyPatch(typeof(MMConversation), "OnGiveAnswer")]
        private static bool OnGiveAnswer_Prefix(int Answer) => Sync?.BeforeAnswer(Answer) ?? true;

        [HarmonyPrefix]
        [HarmonyPatch(typeof(UIDoctrineChoicesMenuController), "MadeChoice")]
        private static bool MadeChoice_Prefix(UIChoiceInfoCard<DoctrineResponse> infoCard, UIDoctrineChoiceInfoBox ____infoBox1) =>
            Sync?.BeforeDoctrine(infoCard == ____infoBox1 ? 0 : 1) ?? true;

        // ---------------- SEQUENCE CAMERA ----------------

        [HarmonyPostfix]
        [HarmonyPatch(typeof(GameManager), nameof(GameManager.OnConversationNew), typeof(bool), typeof(bool), typeof(bool), typeof(PlayerFarming))]
        private static void OnConversationNew_Postfix(bool showLetterBox) => Sync?.OnStageNew(showLetterBox);

        [HarmonyPostfix]
        [HarmonyPatch(typeof(GameManager), nameof(GameManager.OnConversationEnd), typeof(bool), typeof(bool))]
        private static void OnConversationEnd_Postfix() => Sync?.OnStageEnd();

        [HarmonyPrefix]
        [HarmonyPatch(typeof(CameraFollowTarget), "LateUpdate")]
        private static bool CameraFollowTarget_LateUpdate_Prefix(CameraFollowTarget __instance) => Sync?.DriveCamera(__instance) ?? true;

        // ---------------- INPUT AND SKIPS ----------------

        [HarmonyPrefix]
        [HarmonyPatch(typeof(UINavigatorNew), nameof(UINavigatorNew.AllowInputOnlyFromPlayer), MethodType.Setter)]
        private static void AllowInputOnlyFromPlayer_Prefix(ref PlayerFarming value)
        {
            CutsceneSyncService sync = Sync;
            if (sync != null) value = sync.InputOwner(value);
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(LetterBox), nameof(LetterBox.ShowSkipPrompt))]
        private static void ShowSkipPrompt_Postfix() => Sync?.OnSkipPrompt(true);

        [HarmonyPostfix]
        [HarmonyPatch(typeof(LetterBox), nameof(LetterBox.HideSkipPrompt))]
        private static void HideSkipPrompt_Postfix() => Sync?.OnSkipPrompt(false);

        [HarmonyPostfix]
        [HarmonyPatch(typeof(LetterBox), nameof(LetterBox.Hide))]
        private static void LetterBox_Hide_Postfix() => Sync?.OnSkipPrompt(false);

        [HarmonyPrefix]
        [HarmonyPatch(typeof(RewiredGameplayInputSource), nameof(RewiredGameplayInputSource.GetAttackButtonDown))]
        private static bool GetAttackButtonDown_Prefix(ref PlayerFarming playerFarming, ref bool __result) =>
            Sync?.BeforeAttackButton(ref playerFarming, ref __result) ?? true;

        [HarmonyPostfix]
        [HarmonyPatch(typeof(RewiredGameplayInputSource), nameof(RewiredGameplayInputSource.GetAttackButtonDown))]
        private static void GetAttackButtonDown_Postfix(ref bool __result) => Sync?.AfterAttackButton(ref __result);
    }
}
