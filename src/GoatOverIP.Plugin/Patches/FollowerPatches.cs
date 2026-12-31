using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using GoatOverIP.Plugin.Runtime;
using HarmonyLib;
using Lamb.UI;
using UnityEngine;

namespace GoatOverIP.Plugin.Patches
{
    // Followers turn to "the player", which is whoever sits at this machine. Both games show them turned to the same one: the nearer,
    // and the Lamb when it makes no difference. A follower this player is talking to keeps looking at them.
    [HarmonyPatch(typeof(Follower), nameof(Follower.FacePosition))]
    internal static class FollowerFacingPatch
    {
        private static void Prefix(Follower __instance, ref Vector3 positionToFace)
        {
            PlayerFarming own = PlayerFarming.Instance;
            if (own == null || PlayerFarming.players.Count < 2 || positionToFace != own.transform.position || __instance.Brain?.Info == null ||
                Plugin.Runtime?.Session?.IsActive != true || Plugin.Runtime.FollowerSync.DrivesLocally(__instance.Brain.Info.ID)) return;
            float nearest = float.PositiveInfinity;
            foreach (PlayerFarming player in PlayerFarming.players)
            {
                if (player == null || !player.gameObject.activeInHierarchy) continue;
                float distance = Vector2.Distance(player.transform.position, __instance.transform.position) - (player.isLamb ? 0.5f : 0f);
                if (distance >= nearest) continue;
                nearest = distance;
                positionToFace = player.transform.position;
            }
        }
    }

    // Newcomers waiting in the cult.
    [HarmonyPatch]
    internal static class NewcomerPatches
    {
        private static FollowerSyncService Sync => Plugin.Runtime?.FollowerSync;

        [HarmonyPostfix, HarmonyPatch(typeof(FollowerRecruit), "OnEnable")]
        private static void Recruit_OnEnable(FollowerRecruit __instance) => Sync?.OnRecruitEnabled(__instance);

        // Vanilla has one newcomer at a time and forgets about a second one here.
        [HarmonyPostfix, HarmonyPatch(typeof(FollowerRecruit), "OnDisable")]
        private static void Recruit_OnDisable(FollowerRecruit __instance)
        {
            if (Sync?.AnyRecruitExcept(__instance) == true) DataManager.Instance.followerRecruitWaiting = true;
        }

        [HarmonyPostfix, HarmonyPatch(typeof(FollowerRecruit), "Start")]
        private static void Recruit_Start(FollowerRecruit __instance) => Sync?.OnRecruitStarted(__instance);

        [HarmonyPrefix, HarmonyPatch(typeof(FollowerRecruit), nameof(FollowerRecruit.SpawnAnim))]
        private static bool Recruit_SpawnAnim(FollowerRecruit __instance) => Sync?.BeforeSpawnAnim(__instance) ?? true;

        [HarmonyPrefix, HarmonyPatch(typeof(FollowerRecruit), nameof(FollowerRecruit.ManualTriggerAnimateIn))]
        private static bool Recruit_AnimateIn(FollowerRecruit __instance) => Sync?.BeforeAnimateIn(__instance) ?? true;

        [HarmonyPostfix, HarmonyPatch(typeof(FollowerRecruit), nameof(FollowerRecruit.GetLabel))]
        private static void Recruit_GetLabel(FollowerRecruit __instance)
        {
            if (Sync?.IsBusy(__instance) == true) __instance.Label = string.Empty;
        }

        [HarmonyPrefix, HarmonyPatch(typeof(FollowerRecruit), nameof(FollowerRecruit.OnInteract))]
        private static bool Recruit_OnInteract(FollowerRecruit __instance, StateMachine state) =>
            Sync?.BeforeWelcome(__instance, state) ?? true;

        [HarmonyPrefix, HarmonyPatch(typeof(FollowerRecruit), nameof(FollowerRecruit.DoRecruit))]
        private static void Recruit_DoRecruit(FollowerRecruit __instance) => Sync?.BeforeDoRecruit(__instance);

        [HarmonyPrefix, HarmonyPatch(typeof(FollowerRecruit), "CharacterSetupCallback")]
        private static void Recruit_Confirmed(FollowerRecruit __instance) => Sync?.OnWelcomeConfirmed(__instance);

        [HarmonyPostfix, HarmonyPatch(typeof(FollowerManager), nameof(FollowerManager.RecruitFollower))]
        private static void Recruited(FollowerRecruit recruit) => Sync?.OnRecruited(recruit);

        [HarmonyPrefix, HarmonyPatch(typeof(FollowerManager), nameof(FollowerManager.SpawnExistingRecruitsInBase))]
        private static bool SpawnExistingRecruitsInBase(Vector3 position)
        {
            FollowerSyncService sync = Sync;
            if (sync == null) return true;
            sync.SpawnNewcomer(position);
            return false;
        }

        [HarmonyPrefix, HarmonyPatch(typeof(FollowerManager), nameof(FollowerManager.SpawnExistingRecruit))]
        private static bool SpawnExistingRecruit(Vector3 position, ref FollowerRecruit __result)
        {
            FollowerSyncService sync = Sync;
            if (sync == null) return true;
            __result = sync.SpawnNewcomer(position);
            return false;
        }

        [HarmonyPrefix, HarmonyPatch(typeof(FollowerManager), "SpawnRecruit")]
        private static bool SpawnRecruit(FollowerInfo f, ref Vector3 position, ref FollowerRecruit __result)
        {
            FollowerSyncService sync = Sync;
            if (sync == null || sync.BeforeSpawnRecruit(f, ref position, out FollowerRecruit existing)) return true;
            __result = existing;
            return false;
        }
    }

    // The welcome routines ask for PlayerFarming.Instance after every wait.
    [HarmonyPatch]
    internal static class NewcomerActorPatches
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.EnumeratorMoveNext(AccessTools.Method(typeof(FollowerRecruit), "SimpleNewRecruitRoutine"));
            yield return AccessTools.EnumeratorMoveNext(AccessTools.Method(typeof(FollowerRecruit), "CharacterSetupCallback"));
        }

        private static void Prefix() => Plugin.Runtime?.FollowerSync?.KeepActor();
    }

    // Follower tasks: the host's followers live, the client's follow orders.
    [HarmonyPatch]
    internal static class FollowerTaskPatches
    {
        private static FollowerSyncService Sync => Plugin.Runtime?.FollowerSync;

        [HarmonyPrefix, HarmonyPatch(typeof(FollowerBrain), nameof(FollowerBrain.HardSwapToTask))]
        private static bool Brain_HardSwap(FollowerBrain __instance, FollowerTask nextTask) =>
            Sync?.BeforeTaskChange(__instance, nextTask) ?? true;

        [HarmonyPrefix, HarmonyPatch(typeof(FollowerBrain), nameof(FollowerBrain.TransitionToTask))]
        private static bool Brain_Transition(FollowerBrain __instance, FollowerTask nextTask) =>
            Sync?.BeforeTaskChange(__instance, nextTask) ?? true;

        [HarmonyPostfix, HarmonyPatch(typeof(FollowerBrain), nameof(FollowerBrain.SetPersonalOverrideTask))]
        private static void Brain_Override(FollowerBrain __instance, FollowerTaskType Type, StructureBrain.TYPES OverrideStructureType) =>
            Sync?.OnOverrideTask(__instance, Type, OverrideStructureType);

        [HarmonyPrefix, HarmonyPatch(typeof(FollowerBrain), nameof(FollowerBrain.BeginReconsider))]
        private static bool Brain_Reconsider(FollowerBrain __instance, ref bool __result)
        {
            if (Sync?.StandsStill(__instance) != true) return true;
            __instance.ShouldReconsiderTask = false;
            __result = false;
            return false;
        }

        // Native listeners compare this with a structure that changed and then restart the task.
        [HarmonyPrefix, HarmonyPatch(typeof(FollowerBrain), nameof(FollowerBrain.CurrentTaskUsingStructureID), MethodType.Getter)]
        private static bool Brain_UsingStructure(FollowerBrain __instance, ref int __result)
        {
            FollowerTask task = __instance.CurrentTask;
            if (task == null || Sync?.IsMirror(task) != true) return true;
            __result = 0;
            return false;
        }

        [HarmonyPrefix, HarmonyPatch(typeof(FollowerTask), nameof(FollowerTask.End))]
        private static bool Task_End(FollowerTask __instance) => Sync?.BeforeTaskEnd(__instance) ?? true;

        [HarmonyPrefix, HarmonyPatch(typeof(FollowerTask), nameof(FollowerTask.Abort))]
        private static bool Task_Abort(FollowerTask __instance) => Sync?.BeforeTaskEnd(__instance) ?? true;

        [HarmonyPrefix, HarmonyPatch(typeof(FollowerTask), nameof(FollowerTask.Arrive))]
        private static bool Task_Arrive(FollowerTask __instance) => Sync?.BeforeTaskArrive(__instance) ?? true;

        [HarmonyPrefix, HarmonyPatch(typeof(FollowerTask), nameof(FollowerTask.GetDestination))]
        private static bool Task_Destination(FollowerTask __instance, Follower follower, ref Vector3 __result)
        {
            if (Sync?.IsMirror(__instance) != true) return true;
            __result = follower != null ? follower.transform.position : __instance.Brain.LastPosition;
            return false;
        }

        [HarmonyPrefix, HarmonyPatch(typeof(Follower), nameof(Follower.Tick))]
        private static bool Body_Tick(Follower __instance) => Sync?.StandsStill(__instance.Brain) != true;

        [HarmonyPrefix, HarmonyPatch(typeof(SimFollower), nameof(SimFollower.Tick))]
        private static bool Sim_Tick(SimFollower __instance) => Sync?.StandsStill(__instance.Brain) != true;
    }

    // Bodies coming and going start, clean up and restart tasks. On the client none of that is the player's doing.
    [HarmonyPatch]
    internal static class FollowerBodyPatches
    {
        private static FollowerSyncService Sync => Plugin.Runtime?.FollowerSync;

        private static FollowerSyncService BeginReplay(FollowerBrain brain)
        {
            FollowerSyncService sync = Sync;
            if (sync == null) return null;
            sync.DropMirror(brain);
            sync.BeginReplay();
            return sync;
        }

        [HarmonyPrefix, HarmonyPatch(typeof(Follower), nameof(Follower.Init))]
        private static void Body_Init(out FollowerSyncService __state)
        {
            __state = Sync;
            __state?.BeginBody();
        }

        [HarmonyFinalizer, HarmonyPatch(typeof(Follower), nameof(Follower.Init))]
        private static void Body_InitDone(FollowerSyncService __state) => __state?.EndBody();

        [HarmonyPrefix, HarmonyPatch(typeof(FollowerBrain), nameof(FollowerBrain.AddThought), typeof(ThoughtData), typeof(bool))]
        private static bool AddThoughtData() => Sync?.AllowsThoughts ?? true;

        [HarmonyPrefix, HarmonyPatch(typeof(FollowerBrain), nameof(FollowerBrain.AddThought), typeof(Thought), typeof(bool), typeof(bool))]
        private static bool AddThought() => Sync?.AllowsThoughts ?? true;

        [HarmonyPrefix, HarmonyPatch(typeof(Follower), "OnEnable")]
        private static void Body_Enable(Follower __instance, out FollowerSyncService __state) => __state = BeginReplay(__instance.Brain);

        [HarmonyFinalizer, HarmonyPatch(typeof(Follower), "OnEnable")]
        private static void Body_EnableDone(FollowerSyncService __state) => __state?.EndReplay();

        [HarmonyPrefix, HarmonyPatch(typeof(Follower), nameof(Follower.Pause))]
        private static void Body_Pause(Follower __instance, out FollowerSyncService __state) => __state = BeginReplay(__instance.Brain);

        [HarmonyFinalizer, HarmonyPatch(typeof(Follower), nameof(Follower.Pause))]
        private static void Body_PauseDone(FollowerSyncService __state) => __state?.EndReplay();

        [HarmonyPrefix, HarmonyPatch(typeof(Follower), "OnCheckSafeSpawn")]
        private static void Body_SafeSpawn(Follower __instance, out FollowerSyncService __state) => __state = BeginReplay(__instance.Brain);

        [HarmonyFinalizer, HarmonyPatch(typeof(Follower), "OnCheckSafeSpawn")]
        private static void Body_SafeSpawnDone(FollowerSyncService __state) => __state?.EndReplay();

        [HarmonyPrefix, HarmonyPatch(typeof(FollowerBrain), nameof(FollowerBrain.Cleanup))]
        private static void Brain_Cleanup(FollowerBrain __instance, out FollowerSyncService __state) => __state = BeginReplay(__instance);

        [HarmonyFinalizer, HarmonyPatch(typeof(FollowerBrain), nameof(FollowerBrain.Cleanup))]
        private static void Brain_CleanupDone(FollowerSyncService __state) => __state?.EndReplay();

        [HarmonyPrefix, HarmonyPatch(typeof(Follower), nameof(Follower.StartTeleportToTransitionPosition))]
        private static void Teleport(Follower __instance) => Sync?.DropMirror(__instance.Brain);

        [HarmonyPrefix, HarmonyPatch(typeof(SimFollower), MethodType.Constructor, typeof(FollowerBrain))]
        private static void Sim_Create(FollowerBrain brain) => Sync?.DropMirror(brain);

        [HarmonyPrefix, HarmonyPatch(typeof(SimFollower), nameof(SimFollower.Retire))]
        private static void Sim_Retire(SimFollower __instance) => Sync?.DropMirror(__instance.Brain);

        // The host decides who hears the speakers. The client only shows it.
        [HarmonyPrefix, HarmonyPatch(typeof(Follower), "UpdatePropagandaSpeakersThought")]
        private static bool Speakers(Follower __instance)
        {
            if (Sync?.IsClient != true) return true;
            GameObject icon = __instance.PropagandaIcon;
            if (icon == null || __instance.Brain == null) return false;
            bool hears = __instance.Brain.ThoughtExists(Thought.PropogandaSpeakers);
            if (icon.activeSelf != hears) icon.SetActive(hears);
            return false;
        }
    }

    [HarmonyPatch]
    internal static class FollowerTalkPatches
    {
        private static FollowerSyncService Sync => Plugin.Runtime?.FollowerSync;

        [HarmonyPostfix, HarmonyPatch(typeof(interaction_FollowerInteraction), nameof(interaction_FollowerInteraction.OnInteract))]
        private static void Talk_Started(interaction_FollowerInteraction __instance) => Sync?.OnTalkStarted(__instance.follower);

        [HarmonyPrefix, HarmonyPatch(typeof(interaction_FollowerInteraction), "Close", typeof(bool), typeof(bool), typeof(bool))]
        private static void Talk_Closed(interaction_FollowerInteraction __instance, bool reshowMenu)
        {
            if (!reshowMenu) Sync?.OnTalkClosed(__instance.follower);
        }

        // Lightning strikes on the host. The client sees the result.
        [HarmonyPrefix, HarmonyPatch(typeof(interaction_FollowerInteraction), "LightningStrike")]
        private static bool Lightning_Strike() => Sync?.IsClient != true;

        [HarmonyPrefix, HarmonyPatch(typeof(interaction_FollowerInteraction), "ProtectFromLightningIE")]
        private static void Lightning_Stopped(interaction_FollowerInteraction __instance) => Sync?.OnLightningStopped(__instance.follower);

        [HarmonyPostfix, HarmonyPatch(typeof(WorshipperBubble), nameof(WorshipperBubble.Play))]
        private static void Bubble(WorshipperBubble __instance, WorshipperBubble.SPEECH_TYPE Type, float Duration) =>
            Sync?.OnBubble(__instance, Type, Duration);

        // Menus and conversations pause vanilla's cult. With a partner in it, only shared events do.
        [HarmonyTranspiler, HarmonyPatch(typeof(SimulationManager), "Update")]
        private static IEnumerable<CodeInstruction> KeepSimulating(IEnumerable<CodeInstruction> instructions)
        {
            FieldInfo paused = AccessTools.Field(typeof(SimulationManager), "_isPaused");
            MethodInfo menuPaused = AccessTools.PropertyGetter(typeof(UIManager), nameof(UIManager.IsPaused));
            MethodInfo filter = AccessTools.Method(typeof(FollowerTalkPatches), nameof(StopsCult));
            int reads = 0;
            foreach (CodeInstruction instruction in instructions)
            {
                yield return instruction;
                if (!instruction.LoadsField(paused) && !instruction.Calls(menuPaused)) continue;
                reads++;
                yield return new CodeInstruction(OpCodes.Call, filter);
            }
            if (reads == 0) throw new MissingMemberException("SimulationManager.Update no longer checks for a pause");
        }

        private static bool StopsCult(bool paused) => paused && Sync?.KeepsCultRunning != true;
    }
}
