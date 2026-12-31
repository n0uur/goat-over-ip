using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    // While the host is somewhere else, its cult has no bodies, only jobs. The guest's bodies walk to where the job is and then do what
    // the game lets a follower with that job do. The names are the ones the native tasks use.
    internal static class WorkPose
    {
        private static readonly Dictionary<Type, string> Poses = new Dictionary<Type, string>
        {
            [typeof(FollowerTask_ChopTrees)] = "chop-wood",
            [typeof(FollowerTask_ClearRubble)] = "mining",
            [typeof(FollowerTask_ClearWeeds)] = "action",
            [typeof(FollowerTask_CleanWaste)] = "action",
            [typeof(FollowerTask_Forage)] = "action",
            [typeof(FollowerTask_Farm)] = "action",
            [typeof(FollowerTask_Handyman)] = "action",
            [typeof(FollowerTask_Rancher)] = "action",
            [typeof(FollowerTask_Janitor)] = "sweep-floor",
            [typeof(FollowerTask_Build)] = "build",
            [typeof(FollowerTask_BuildProject)] = "build",
            [typeof(FollowerTask_Cook)] = "cook",
            [typeof(FollowerTask_Brew)] = "Drinking/bartender-shaker",
            [typeof(FollowerTask_Refinery)] = "Buildings/refine",
            [typeof(FollowerTask_Research)] = "astrologer",
            [typeof(FollowerTask_Study)] = "studying",
            [typeof(FollowerTask_Pray)] = "pray",
            [typeof(FollowerTask_PrayPassive)] = "pray",
            [typeof(FollowerTask_DanceCircleLead)] = "dance",
            [typeof(FollowerTask_DanceCircleFollow)] = "dance",
            [typeof(FollowerTask_DanceFirePit)] = "dance",
            [typeof(FollowerTask_EatMeal)] = "Food/food_eat",
            [typeof(FollowerTask_EatStoredFood)] = "Food/food_eat",
            [typeof(FollowerTask_Sleep)] = "sleep",
            [typeof(FollowerTask_SleepBedRest)] = "sleep_bedrest",
            [typeof(FollowerTask_Imprisoned)] = "Prison/stocks"
        };

        /// <summary>What a follower with this task plays once it is there, or null when it does nothing in one place.</summary>
        internal static string Of(FollowerTask task, int structure)
        {
            if (task == null) return null;
            if (task is FollowerTask_ResourceStation)
                return StructureManager.GetStructureByID<Structures_LumberjackStation>(structure)?.Data?.LootToDrop == InventoryItem.ITEM_TYPE.LOG ? "chop-wood" : "mining";
            return Poses.TryGetValue(task.GetType(), out string pose) ? pose : null;
        }

        /// <summary>Where the game has a follower stand for this job. The guest's tasks are only pictures of the host's and cannot be asked.</summary>
        internal static Vector3 Spot(Follower body, FollowerTask task, StructureBrain work)
        {
            Vector3 middle = work.Data.Position;
            int id = work.Data.ID;
            FollowerInfo info = body.Brain._directInfoAccess;
            float side = info.ID % 2 == 0 ? 1f : -1f;
            Transform mark = null;
            switch (task)
            {
                case FollowerTask_ResourceStation _:
                    mark = LumberjackStation.LumberjackStations.Find(one => one != null && one.Structure?.Structure_Info?.ID == id)?.FollowerPosition?.transform;
                    break;
                case FollowerTask_Refinery _:
                    mark = Interaction_Refinery.Refineries.Find(one => one != null && one.Structure?.Structure_Info?.ID == id)?.FollowerPosition?.transform;
                    break;
                case FollowerTask_Cook _:
                    mark = Interaction_FollowerKitchen.FollowerKitchens.Find(one => one != null && one.StructureInfo?.ID == id)?.CookPosition?.transform;
                    break;
                case FollowerTask_Brew _:
                    mark = Interaction_Pub.Pubs.Find(one => one != null && one.Structure?.Structure_Info?.ID == id)?.FollowerPosiiton?.transform;
                    break;
                case FollowerTask_Imprisoned _:
                    mark = Prison.Prisons.Find(one => one != null && one.StructureInfo?.ID == id)?.PrisonerLocation;
                    break;
                case FollowerTask_Sleep _:
                case FollowerTask_SleepBedRest _:
                    Dwelling home = Dwelling.GetDwellingByID(id);
                    return home != null && home.Positions.Count > 0 ? home.GetDwellingSlotPosition(info.DwellingSlot) : middle;
                case FollowerTask_ChopTrees _:
                    return middle + new Vector3(side, 0f, -0.5f);
                case FollowerTask_Forage _:
                    return middle + new Vector3(0.4f * side, -0.2f);
                case FollowerTask_ClearWeeds _:
                case FollowerTask_CleanWaste _:
                    return middle + new Vector3(-0.2f, 0f);
                case FollowerTask_Farm _:
                    return work is Structures_FarmerPlot ? middle + new Vector3(-Farm.FarmTileSize, 0f) : middle;
                case FollowerTask_Janitor _:
                case FollowerTask_EatMeal _:
                    return middle;
            }
            if (mark != null) return mark.position;
            // Several at the same thing do not stand inside each other.
            float angle = info.ID * 2.4f;
            return middle + new Vector3(Mathf.Cos(angle), Mathf.Sin(angle)) * 0.75f;
        }

        internal static void Begin(Follower body, string pose, Vector3 work)
        {
            if (body.Spine?.AnimationState == null || body.Spine.Skeleton.Data.FindAnimation(pose) == null) return;
            if (body.State.CURRENT_STATE == StateMachine.State.CustomAnimation && body.Spine.AnimationState.GetCurrent(WorldSyncService.BodyTrack)?.Animation?.Name == pose) return;
            body.State.CURRENT_STATE = StateMachine.State.CustomAnimation;
            if (Vector2.Distance(body.transform.position, work) > 0.1f) body.FacePosition(work);
            body.SetBodyAnimation(pose, true);
        }

        /// <summary>Back to standing there, whatever was going on.</summary>
        internal static void Settle(Follower body)
        {
            if (body == null || body.State == null || body.Spine?.AnimationState == null) return;
            body.ClearPath();
            body.State.CURRENT_STATE = StateMachine.State.Idle;
            body.ResetStateAnimations();
            body.SetBodyAnimation("idle", true);
        }

        // Some jobs go from one thing to the next. The game keeps what they are at under a name of its own, and says they use nothing.
        private static readonly Dictionary<Type, FieldInfo> Targets = new Dictionary<Type, FieldInfo>
        {
            [typeof(FollowerTask_ChopTrees)] = AccessTools.Field(typeof(FollowerTask_ChopTrees), "_treeID"),
            [typeof(FollowerTask_ClearRubble)] = AccessTools.Field(typeof(FollowerTask_ClearRubble), "_rubbleID"),
            [typeof(FollowerTask_ClearWeeds)] = AccessTools.Field(typeof(FollowerTask_ClearWeeds), "_weedID"),
            [typeof(FollowerTask_CleanWaste)] = AccessTools.Field(typeof(FollowerTask_CleanWaste), "_wasteID"),
            [typeof(FollowerTask_Forage)] = AccessTools.Field(typeof(FollowerTask_Forage), "_berryID"),
            [typeof(FollowerTask_Farm)] = AccessTools.Field(typeof(FollowerTask_Farm), "_farmPlotID"),
            [typeof(FollowerTask_Janitor)] = AccessTools.Field(typeof(FollowerTask_Janitor), "_targetID")
        };

        /// <summary>Host: the structure a follower works at, or 0.</summary>
        internal static int TargetOf(FollowerTask task)
        {
            if (task == null) return 0;
            if (Targets.TryGetValue(task.GetType(), out FieldInfo field) && field != null && field.GetValue(task) is int id && id > 0) return id;
            return Mathf.Max(0, task.UsingStructureID);
        }

        /// <summary>Done wherever they are.</summary>
        internal static bool IsAnywhere(FollowerTask task) => task is FollowerTask_DanceCircleLead || task is FollowerTask_DanceCircleFollow || task is FollowerTask_DanceFirePit;
    }
}
