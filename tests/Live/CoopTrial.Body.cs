using System;
using System.Collections;
using System.Linq;
using UnityEngine;
using MP = GoatOverIP.Plugin.Plugin;

// GOIP_COOP_ONLY=body: one carries the dead, and the other sees it.
public sealed partial class CoopTrial
{
    private static string Holds(PlayerFarming who) => $"{who.state.CURRENT_STATE} plays {Playing(who)} body {who.CarryingDeadFollowerID} parts " +
        string.Join(",", who.Spine.Skeleton.Slots.Where(slot => slot.Attachment != null && slot.A > 0f && slot.Data.Name.IndexOf("corpse", StringComparison.OrdinalIgnoreCase) >= 0).Select(slot => $"{slot.Data.Name}={slot.Attachment.Name}"));

    private IEnumerator CarryBodies()
    {
        // The first body ever is explained instead of picked up.
        DataManager.Instance.OnboardedDeadFollower = true;
        for (int turn = 0; turn < 2; turn++)
        {
            bool carries = _host == (turn == 0);
            // On the meadow. Anywhere else the game moves it to a place of its own choice.
            Vector3 place = new Vector3(-3f, -4f);
            if (_host)
            {
                FollowerInfo info = FollowerInfo.NewCharacter(FollowerLocation.Base);
                DataManager.Instance.Followers_Dead.Add(info);
                DataManager.Instance.Followers_Dead_IDs.Add(info.ID);
                StructuresData body = StructuresData.GetInfoByType(StructureBrain.TYPES.DEAD_WORSHIPPER, 0);
                body.FollowerID = info.ID;
                body.BodyWrapped = true;
                StructureManager.BuildStructure(FollowerLocation.Base, body, place + new Vector3(3f, -4f), Vector2Int.one, false, made => made.GetComponent<DeadWorshipper>().Setup(), null);
            }
            DeadWorshipper lies = null;
            yield return Within(15f, () => (lies = DeadWorshipper.DeadWorshippers.FirstOrDefault(one => one != null && one.gameObject.activeInHierarchy)) != null, "The body is not here");
            yield return new WaitForSecondsRealtime(1f);
            int id = lies.StructureInfo.FollowerID;
            Local.transform.position = lies.transform.position + (carries ? new Vector3(0f, -0.5f) : new Vector3(3f, -1f));
            CameraFollowTarget.Instance.SnapTo(Local.transform.position);
            yield return new WaitForSecondsRealtime(1f);
            yield return Both("body" + turn);
            if (carries)
            {
                Interaction_HarvestMeat take = lies.GetComponentInChildren<Interaction_HarvestMeat>();
                HarmonyLib.AccessTools.Field(typeof(Interaction), "_playerFarming").SetValue(take, Local);
                take.OnInteract(Local.state);
            }
            yield return new WaitForSecondsRealtime(2f);
            PlayerFarming carrier = carries ? Local : Remote;
            bool onGround = lies != null && lies.Spine.gameObject.activeInHierarchy && lies.Spine.GetComponent<MeshRenderer>().enabled;
            string holds = Holds(carrier);
            MP.Log.Info($"[trial] body {id}, carries={carries}: {holds}; lies on the ground {onGround}");
            Shot("carry" + turn);
            yield return Both("carried" + turn, holds);
            if (ReadPartner("carried" + turn) != holds) throw new Exception($"Carrying: {holds} here, {ReadPartner("carried" + turn)} there");
            if (!carries && onGround) throw new Exception("The body still lies here");
            if (carries) CameraFollowTarget.Instance.SnapTo((Local.transform.position += new Vector3(-3f, 0f)));
            yield return new WaitForSecondsRealtime(1f);
            if (carries) lies.GetComponentInChildren<Interaction_HarvestMeat>(true).DropBody();
            yield return new WaitForSecondsRealtime(2.5f);
            DeadWorshipper[] all = DeadWorshipper.DeadWorshippers.Where(one => one != null && one.gameObject.activeInHierarchy && one.Spine.gameObject.activeInHierarchy).ToArray();
            string left = string.Join(" ", all.Select(one => $"{one.StructureInfo.FollowerID}@{one.transform.position.x:F0},{one.transform.position.y:F0}"));
            MP.Log.Info($"[trial] put down: {left}; {Holds(carrier)}");
            yield return Both("dropped" + turn, left);
            if (all.Length != 1 || ReadPartner("dropped" + turn) != left) throw new Exception($"Put down {left} here, {ReadPartner("dropped" + turn)} there");
            if (_host) StructureManager.RemoveStructure(all[0].Structure.Brain);
            yield return Within(8f, () => !DeadWorshipper.DeadWorshippers.Any(one => one != null && one.gameObject.activeInHierarchy), "The body never goes");
            yield return Both("buried" + turn);
        }
    }
}
