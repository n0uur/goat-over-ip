using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using GoatOverIP.Plugin.Runtime;
using HarmonyLib;
using MMTools;
using UnityEngine;
using MP = GoatOverIP.Plugin.Plugin;

// GOIP_COOP_ONLY=away: the host leaves the cult, and its followers are still seen working by the guest who stays.
public sealed partial class CoopTrial
{
    private static string PoseOf(Follower body, FollowerTask task) => (string)AccessTools.Method(AccessTools.TypeByName("GoatOverIP.Plugin.Runtime.WorkPose"), "Of")
        .Invoke(null, new object[] { task, task?.UsingStructureID ?? 0 });

    private static string Doing(Follower body)
    {
        FollowerTask task = body.Brain.CurrentTask;
        return $"{body.Brain.Info.ID} {task?.GetType().Name ?? "nothing"} at {body.transform.position.x:F1},{body.transform.position.y:F1} {body.State.CURRENT_STATE} plays {body.Spine.AnimationState.GetCurrent(1)?.Animation?.Name} should {PoseOf(body, task) ?? "-"}";
    }

    // The game's own scene, with whichever player gives the reward. The other sees as many orbs fly to them.
    private IEnumerator LevelUp(bool hostActs)
    {
        string turn = hostActs ? "host" : "guest";
        bool acts = _host == hostActs;
        yield return Within(20f, () => !LetterBox.IsPlaying && UIMenuBaseCount() == 0 && Local.state.CURRENT_STATE == StateMachine.State.Idle, "Not free before the reward");
        Follower body = Follower.Followers.Where(f => f.Brain?.Info != null).OrderBy(f => f.Brain.Info.ID).ElementAt(hostActs ? 0 : 1);
        Local.transform.position = body.transform.position + new Vector3(acts ? -1.5f : 2f, acts ? 0f : -2f);
        CameraFollowTarget.Instance.SnapTo(Local.transform.position);
        yield return new WaitForSecondsRealtime(1f);
        int before = (int)ViewsField("OrbsShown");
        yield return Both("reward-" + turn);
        if (acts)
        {
            interaction_FollowerInteraction talk = body.Interaction_FollowerInteraction;
            talk.state = Local.state;
            AccessTools.Field(typeof(Interaction), "_playerFarming").SetValue(talk, Local);
            bool done = false;
            MP.Log.Info($"[trial] {turn} rewards {body.Brain.Info.Name}, unlock available {GameManager.HasUnlockAvailable()}");
            talk.StartCoroutine(talk.LevelUpRoutine(FollowerTaskType.None, () => done = true));
            yield return Within(20f, () => done, "The reward never ends");
        }
        else
        {
            yield return new WaitForSecondsRealtime(1f);
            Shot("reward-" + turn);
        }
        yield return Both("rewarded-" + turn);
        yield return new WaitForSecondsRealtime(1f);
        int shown = (int)ViewsField("OrbsShown") - before;
        MP.Log.Info($"[trial] {turn} rewarded a follower, acts={acts}, orbs shown here {shown}");
        if (shown != (acts ? 0 : 20)) throw new Exception($"{turn} rewarded a follower, and {shown} orbs are shown here");
        yield return Both("rewardSeen-" + turn);
    }

    private static int UIMenuBaseCount() => Lamb.UI.UIMenuBase.ActiveMenus.Count;

    private IEnumerator WorkWithoutHost()
    {
        yield return Both("awayBegin");
        yield return LevelUp(hostActs: true);
        yield return LevelUp(hostActs: false);
        if (_host)
        {
            int[] trees = FindObjectsOfType<Interaction_Woodcutting>().Where(t => t.StructureBrain != null && !t.StructureBrain.Data.IsSapling && !((Structures_Tree)t.StructureBrain).TreeChopped)
                .Select(t => t.StructureInfo.ID).OrderBy(id => id).ToArray();
            int[] rocks = FindObjectsOfType<Interaction_PlayerClearRubble>().Where(r => r.rubble?.structureBrain != null).Select(r => r.rubble.StructureInfo.ID).OrderBy(id => id).ToArray();
            MP.Log.Info($"[trial] {trees.Length} trees, {rocks.Length} rocks, {FollowerBrain.AllBrains.Count} followers");
            FollowerBrain[] brains = FollowerBrain.AllBrains.OrderBy(b => b.Info.ID).Take(2).ToArray();
            brains[0].HardSwapToTask(new FollowerTask_ChopTrees(trees[0]));
            brains[1].HardSwapToTask(rocks.Length > 0 ? (FollowerTask)new FollowerTask_ClearRubble(rocks[0]) : new FollowerTask_ChopTrees(trees[1]));
            StructureManager.BuildStructure(FollowerLocation.Base, StructuresData.GetInfoByType(StructureBrain.TYPES.LUMBERJACK_STATION, 0), Local.transform.position + new Vector3(4f, -4f), new Vector2Int(3, 3));
            yield return new WaitForSecondsRealtime(2f);
            Mark("jobs");
            MMTransition.Play(MMTransition.TransitionType.ChangeRoomWaitToResume, MMTransition.Effect.BlackFade, "Hub-Shore", 1f, string.Empty, null);
            yield return new WaitUntil(() => PlayerFarming.Location != FollowerLocation.Base && PlayerFarming.Location != FollowerLocation.None && !MMTransition.IsPlaying && Local != null);
            Mark("hostAway");
            // Work they had already begun would go on by itself. These jobs are new, and near enough to walk to.
            yield return new WaitForSecondsRealtime(3f);
            int[] Near(IEnumerable<StructureBrain> things, FollowerBrain who) => things.Where(b => b.Data.Location == FollowerLocation.Base && !b.Data.Destroyed)
                .OrderBy(b => Vector2.Distance(b.Data.Position, who.LastPosition)).Select(b => b.Data.ID).ToArray();
            brains[0].HardSwapToTask(new FollowerTask_ClearRubble(Near(StructureManager.GetAllStructuresOfType<Structures_Rubble>(), brains[0])[1]));
            brains[1].HardSwapToTask(new FollowerTask_ChopTrees(Near(StructureManager.GetAllStructuresOfType<Structures_Tree>().Where(t => !t.TreeChopped && !t.Data.IsSapling), brains[1])[1]));
            MP.Log.Info($"[trial] new jobs from afar: {string.Join(", ", brains.Select(b => $"{b.Info.ID} {b.CurrentTask?.GetType().Name} at {b.CurrentTask?.UsingStructureID}"))}");
            Mark("newJobs");
            yield return new WaitUntil(() => Partner("seenWorking"));
            brains[0].HardSwapToTask(new FollowerTask_ResourceStation(StructureManager.GetAllStructuresOfType<Structures_LumberjackStation>().First(one => one.Data.Location == FollowerLocation.Base).Data.ID));
            Mark("hutJob", brains[0].Info.ID.ToString());
            yield return new WaitUntil(() => Partner("hutSeen"));
            MMTransition.Play(MMTransition.TransitionType.ChangeRoomWaitToResume, MMTransition.Effect.BlackFade, "Base Biome 1", 1f, string.Empty, null);
            yield return new WaitUntil(() => PlayerFarming.Location == FollowerLocation.Base && !MMTransition.IsPlaying && Local != null && Remote != null);
            yield return new WaitForSecondsRealtime(4f);
            yield return Both("hostBack", string.Join(";", Follower.Followers.OrderBy(f => f.Brain.Info.ID).Select(f => $"{f.Brain.Info.ID} {f.Spine.AnimationState.GetCurrent(1)?.Animation?.Name}")));
            yield break;
        }

        yield return new WaitUntil(() => Partner("hostAway"));
        var began = Follower.Followers.ToDictionary(f => f.Brain.Info.ID, f => f.Spine.AnimationState.GetCurrent(1)?.Animation?.Name);
        MP.Log.Info($"[trial] when the host left: {string.Join("; ", began.Select(b => $"{b.Key} {b.Value}"))}");
        yield return new WaitUntil(() => Partner("newJobs"));
        var worked = new Dictionary<int, HashSet<string>>();
        string last = null;
        float tell = 0f;
        for (float end = Time.realtimeSinceStartup + 40f; Time.realtimeSinceStartup < end;)
        {
            yield return null;
            foreach (Follower body in Follower.Followers)
            {
                string pose = PoseOf(body, body.Brain.CurrentTask);
                if (pose != null && pose != began[body.Brain.Info.ID] && body.Spine.AnimationState.GetCurrent(1)?.Animation?.Name == pose)
                {
                    if (!worked.TryGetValue(body.Brain.Info.ID, out HashSet<string> poses)) worked[body.Brain.Info.ID] = poses = new HashSet<string>();
                    if (poses.Add(pose))
                    {
                        CameraFollowTarget.Instance.SnapTo(body.transform.position);
                        Local.transform.position = body.transform.position + new Vector3(2f, -1.5f);
                        yield return new WaitForSecondsRealtime(0.8f);
                        Shot($"away-{body.Brain.Info.ID}-{pose.Replace('/', '_')}");
                    }
                }
            }
            string now = string.Join(" | ", Follower.Followers.OrderBy(f => f.Brain.Info.ID).Select(Doing));
            if (now != last && Time.realtimeSinceStartup > tell)
            {
                tell = Time.realtimeSinceStartup + 1f;
                MP.Log.Info("[trial] away: " + now);
                last = now;
            }
        }
        MP.Log.Info($"[trial] worked without the host: {string.Join("; ", worked.Select(w => $"{w.Key} {string.Join(",", w.Value)}"))}");
        if (worked.Count == 0) throw new Exception("Nobody is seen working while the host is away: " + last);
        Mark("seenWorking");
        yield return new WaitUntil(() => Partner("hutJob"));
        Follower worker = FollowerManager.FindFollowerByID(int.Parse(ReadPartner("hutJob")));
        LumberjackStation hut = LumberjackStation.LumberjackStations.FirstOrDefault(one => one != null);
        if (hut == null) throw new Exception("The hut is not here");
        float HutOff() => Vector2.Distance(worker.transform.position, hut.FollowerPosition.transform.position);
        yield return Within(30f, () => worker.Spine.AnimationState.GetCurrent(1)?.Animation?.Name == "chop-wood" && HutOff() < 0.2f, () => $"Nobody works in the hut: {Doing(worker)}, {HutOff():F2} off");
        CameraFollowTarget.Instance.SnapTo(worker.transform.position);
        Local.transform.position = worker.transform.position + new Vector3(3f, -2f);
        yield return new WaitForSecondsRealtime(1.5f);
        MP.Log.Info($"[trial] in the hut: {Doing(worker)}, {HutOff():F2} off its place, {Vector2.Distance(worker.transform.position, hut.transform.position):F2} from its middle");
        if (HutOff() > 0.2f) throw new Exception("The worker does not stay in the hut");
        Shot("hut");
        yield return new WaitForSecondsRealtime(0.5f);
        Mark("hutSeen");
        yield return Both("hostBack", string.Empty);
        string here = string.Join(";", Follower.Followers.OrderBy(f => f.Brain.Info.ID).Select(f => $"{f.Brain.Info.ID} {f.Spine.AnimationState.GetCurrent(1)?.Animation?.Name}"));
        MP.Log.Info($"[trial] with the host again: {here}; there {ReadPartner("hostBack")}");
    }
}
