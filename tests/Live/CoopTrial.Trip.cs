using System;
using System.Collections;
using System.Linq;
using GoatOverIP.Plugin.Runtime;
using HarmonyLib;
using MMTools;
using UnityEngine;
using MP = GoatOverIP.Plugin.Plugin;

// GOIP_COOP_ONLY=trip: each player leaves the cult alone and comes back while the other stays.
public sealed partial class CoopTrial
{
    private bool _watchTrip;
    private int _tagAlong, _painted;
    private int _ownWarps, _partnerWarps, _partnerMoved, _ownStolen;
    private string _ownBefore, _partnerBefore;

    private static string Playing(PlayerFarming who) => who == null || who.Spine == null || !who.gameObject.activeInHierarchy ? null : who.Spine.AnimationState?.GetCurrent(0)?.Animation?.Name;

    private void WatchTrip()
    {
        // Only what can be seen counts: the walk itself has to go on.
        if (Only("trip") && Remote != null && Remote.Spine != null && Remote.gameObject.activeInHierarchy && !MMTransition.IsPlaying &&
            MP.Runtime.Session.GetPrimaryRemote() is GoatOverIP.Core.Session.RemotePlayerInfo there && there.HasState && there.Location != (int)PlayerFarming.Location &&
            Remote.Spine.TryGetComponent(out MeshRenderer body) && body.enabled && !body.forceRenderingOff) _tagAlong++;
        _painted = Local != null && Local.Spine != null && Remote != null && Remote.Spine != null && (Local.Spine.CustomMaterialOverride.Count > 0 || Remote.Spine.CustomMaterialOverride.Count > 0) ? _painted + 1 : 0;
        if (!_watchTrip) return;
        string own = Playing(Local), partner = Playing(Remote);
        if (own != _ownBefore && own == "warp-in-up") _ownWarps++;
        if (partner != _partnerBefore && partner != null && (partner == "warp-in-up" || partner == "spawn-goat" || partner == "respawn-fast-goat")) _partnerWarps++;
        if (own != _ownBefore && (own == "spawn-goat" || own == "respawn-fast-goat")) _ownStolen++;
        _ownBefore = own;
        _partnerBefore = partner;
    }

    private static object Waiting => MP.Runtime.CrusadeSync.Coordinator.ActiveProposal;

    private static IEnumerator Within(float seconds, Func<bool> done, string otherwise) => Within(seconds, done, () => otherwise);

    private static IEnumerator Within(float seconds, Func<bool> done, Func<string> otherwise)
    {
        for (float end = Time.realtimeSinceStartup + seconds; !done();)
        {
            if (Time.realtimeSinceStartup > end) throw new Exception(otherwise());
            yield return null;
        }
    }

    // The cult's scenery is switched on and off tile by tile, by a box around the camera. Is anything off that would be on screen?
    private static void ReportScenery(string where)
    {
        BaseBiomeAreaCulling culling = FindObjectOfType<BaseBiomeAreaCulling>();
        if (culling == null)
        {
            MP.Log.Info($"[trial] scenery at {where}: no tiles here");
            return;
        }
        Camera camera = CameraManager.instance.CameraRef;
        Plane[] view = GeometryUtility.CalculateFrustumPlanes(camera);
        int off = 0;
        var seen = new System.Collections.Generic.List<string>();
        foreach (BaseBiomeAreaCulling.CullableArea tile in Field<System.Collections.Generic.List<BaseBiomeAreaCulling.CullableArea>>(culling, "_areaList"))
        {
            if (tile.isLoaded || tile.reference == null) continue;
            off++;
            foreach (Transform thing in tile.reference.transform)
            {
                // Its own bounds are empty while it is off.
                Vector3 at = camera.WorldToViewportPoint(thing.position);
                if (thing.gameObject.activeSelf && at.z > 0f && at.x > 0.02f && at.x < 0.98f && at.y > 0.02f && at.y < 0.98f)
                    seen.Add($"{thing.name}@{thing.position.x:F0},{thing.position.y:F0} screen {at.x:F2},{at.y:F2}");
            }
        }
        MP.Log.Info($"[trial] scenery at {where}: camera {camera.transform.position:F1} size {camera.orthographicSize:F1} ortho={camera.orthographic} fov={camera.fieldOfView:F0}; {off} tiles off, {seen.Count} things missing on screen: {string.Join("; ", seen.GetRange(0, Math.Min(seen.Count, 12)))}");
    }

    // The guest works at home while the host is somewhere else. Every hit is counted by the host, so each has to be answered.
    private IEnumerator WorkAlone()
    {
        int done = 0;
        foreach (StructureBrain brain in StructureManager.StructuresAtLocation(FollowerLocation.Base).ToArray())
        {
            if (brain?.Data == null || brain.Data.Destroyed || brain.Data.IsSapling) continue;
            bool tree = brain is Structures_Tree { TreeChopped: false }, rock = brain is Structures_Rubble { ProgressFinished: false };
            if (!tree && !rock) continue;
            string kind = brain.GetType().Name;
            if (tree && done % 2 == 1 || rock && done % 2 == 0) continue;
            float target = tree ? brain.Data.ProgressTarget : ((Structures_Rubble)brain).RemovalDurationInGameMinutes, hit = target / 5f;
            var steps = new System.Text.StringBuilder();
            float begun = Time.realtimeSinceStartup;
            int swings = 0;
            while (!brain.Data.Destroyed && brain.Data.Progress < target && Time.realtimeSinceStartup - begun < 12f)
            {
                if (tree) ((Structures_Tree)brain).TreeHit(hit);
                else ((Structures_Rubble)brain).RemovalProgress += hit;
                swings++;
                yield return new WaitForSecondsRealtime(0.25f);
                steps.Append($" {brain.Data.Progress:F1}");
            }
            bool finished = brain.Data.Destroyed || brain.Data.Progress >= target;
            MP.Log.Info($"[trial] alone at home: {kind} {brain.Data.ID}, {target:F0} needed, after {swings} swings:{steps} finished={finished}");
            if (!finished) throw new Exception($"{kind} was never finished while the host was away");
            if (++done == 4) break;
        }
        if (done == 0) throw new Exception("Nothing to work on at home");
    }

    // The marker has to stand on the side of the screen the partner is on, whichever way that is.
    private IEnumerator Around()
    {
        // The Goat is being summoned, and has no marker until it is there.
        yield return Within(20f, () => MP.Runtime.Arrival.Over && !LetterBox.IsPlaying, "The Goat never arrived");
        yield return new WaitForSecondsRealtime(0.5f);
        Vector3 home = Local.transform.position;
        string name = PlayerFarming.players[0] == Remote ? "_playerOneWidget" : "_playerTwoWidget";
        foreach (Vector3 away in new[] { new Vector3(0f, 24f), new Vector3(0f, -22f), new Vector3(24f, 0f), new Vector3(-24f, 0f) })
        {
            if (_host)
            {
                // Moves only the picture of the partner's place: this side of the map has walls.
                Local.transform.position = home;
            }
            else Local.transform.position = home + away;
            CameraFollowTarget.Instance.SnapTo(Local.transform.position);
            string step = $"around{away.x}{away.y}";
            Mark(step);
            yield return new WaitUntil(() => Partner(step));
            yield return new WaitForSecondsRealtime(1.5f);
            var marker = Field<UnityEngine.UI.Image>(HUD_Manager.Instance, name);
            Vector3 way = Remote.transform.position - Local.transform.position;
            Vector2 at = marker.rectTransform.position;
            float right = at.x - Screen.width * 0.42f, up = at.y - Screen.height * 0.48f;
            MP.Log.Info($"[trial] partner is {way:F1} away, marker shown={marker.gameObject.activeInHierarchy} at {at:F0} of {Screen.width}x{Screen.height}, raw {CameraManager.instance.CameraRef.WorldToScreenPoint(Remote.transform.position):F0}");
            ReportScenery($"{Local.transform.position:F1}");
            ScreenCapture.CaptureScreenshot(FileName(_role, step + ".png"));
            Vector3 view = CameraManager.instance.CameraRef.WorldToViewportPoint(Remote.transform.position);
            if (view.z > 0f && view.x > 0f && view.x < 1f && view.y > 0f && view.y < 0.9f)
            {
                if (marker.gameObject.activeInHierarchy) throw new Exception("A marker for a partner in plain sight");
                Mark(step + "seen");
                yield return new WaitUntil(() => Partner(step + "seen"));
                continue;
            }
            if (!marker.gameObject.activeInHierarchy) throw new Exception($"No marker for a partner {way:F1} away");
            if (Mathf.Abs(way.y) > Mathf.Abs(way.x) ? up * way.y <= 0f : right * way.x <= 0f) throw new Exception($"The marker at {at:F0} points the wrong way for a partner {way:F1} away");
            Mark(step + "seen");
            yield return new WaitUntil(() => Partner(step + "seen"));
        }
        Local.transform.position = home;
        CameraFollowTarget.Instance.SnapTo(home);
        yield return new WaitForSecondsRealtime(1.5f);
    }

    private IEnumerator Trip()
    {
        yield return Pause(2f);
        yield return Around();
        for (int turn = 0; turn < 2; turn++)
        {
            bool travels = _host == (turn == 0);
            Mark("trip" + turn);
            yield return new WaitUntil(() => Partner("trip" + turn));
            _ownWarps = _partnerWarps = _ownStolen = 0;
            _ownBefore = _partnerBefore = null;
            Vector3 stays = Local.transform.position;
            if (travels)
            {
                MMTransition.Play(MMTransition.TransitionType.ChangeRoomWaitToResume, MMTransition.Effect.BlackFade, "Hub-Shore", 1f, string.Empty, null);
                yield return new WaitUntil(() => PlayerFarming.Location != FollowerLocation.Base && PlayerFarming.Location != FollowerLocation.None && !MMTransition.IsPlaying && Local != null);
                yield return new WaitForSecondsRealtime(0.5f);
                Mark("away" + turn, PlayerFarming.Location.ToString());
                yield return new WaitUntil(() => Partner("alone" + turn));
                // The partner waits at a gate at home, and this player hears of it here.
                yield return Within(6f, () => Waiting != null, "No word of the partner at the gate");
                yield return new WaitForSecondsRealtime(0.4f);
                ScreenCapture.CaptureScreenshot(FileName(_role, "gate" + turn + ".png"));
                yield return new WaitUntil(() => Partner("worked" + turn));
                _watchTrip = true;
                MMTransition.Play(MMTransition.TransitionType.ChangeRoomWaitToResume, MMTransition.Effect.BlackFade, "Base Biome 1", 1f, string.Empty, null);
                yield return new WaitUntil(() => PlayerFarming.Location == FollowerLocation.Base && !MMTransition.IsPlaying && Local != null && Remote != null);
                yield return new WaitForSecondsRealtime(1.2f);
                ScreenCapture.CaptureScreenshot(FileName(_role, "trip" + turn + ".png"));
                yield return Within(15f, () => _riseAt < 0f && Local.state.CURRENT_STATE == StateMachine.State.Idle && !LetterBox.IsPlaying, "The arrival does not end");
                yield return new WaitForSecondsRealtime(0.4f);
                if (Waiting == null) throw new Exception("The notice was lost on the way");
                Mark("back" + turn, $"{Remote.transform.position.x:F1},{Remote.transform.position.y:F1}");
            }
            else
            {
                yield return new WaitUntil(() => Partner("away" + turn));
                // Not where somebody arrives.
                stays = Local.transform.position += new Vector3(3f, -2f, 0f);
                yield return new WaitForSecondsRealtime(0.4f);
                stays = Local.transform.position;
                _watchTrip = true;
                Mark("alone" + turn, $"{stays.x:F1},{stays.y:F1}");
                // What touching a gate does, without one: a new cult has none open.
                var gate = MP.Runtime.CrusadeSync.Coordinator.CreateProposal(MP.Runtime.Session.LocalPlayerId, MP.Runtime.Session.LocalPlayerName, (int)FollowerLocation.Dungeon1_1, "Dungeon1");
                gate.SourceScene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
                gate.SourceLocation = (int)PlayerFarming.Location;
                AccessTools.Field(typeof(CrusadeSyncService), "_gateTouched").SetValue(MP.Runtime.CrusadeSync, stays);
                AccessTools.Field(typeof(CrusadeSyncService), "_nextProposal").SetValue(MP.Runtime.CrusadeSync, 0f);
                if (!_host) yield return WorkAlone();
                Mark("worked" + turn);
                yield return new WaitUntil(() => Partner("back" + turn));
                if (Waiting == null) throw new Exception("The wait ended by itself");
            }
            yield return Within(6f, () => _riseAt < 0f, "The arrival does not end");
            yield return new WaitForSecondsRealtime(0.3f);
            _watchTrip = false;
            if (_riseWrong != null) throw new Exception(_riseWrong);
            MP.Log.Info($"[trial] trip {turn}, travels={travels}: own arrivals {_ownWarps}, partner's {_partnerWarps}, summoned {_ownStolen}, moved {Vector3.Distance(stays, Local.transform.position):F1}, state {Local.state.CURRENT_STATE}, partner shown {Remote != null && Remote.gameObject.activeInHierarchy}");
            MP.Log.Info($"[trial] trip {turn}: the absent partner was seen for {_tagAlong} frames, somebody is painted since {_painted} frames");
            if (_tagAlong > 2) throw new Exception($"The partner came along for {_tagAlong} frames");
            if (_painted > 0) throw new Exception("Somebody is still black from the burst");
            if (travels && _ownWarps != 1) throw new Exception($"The traveller arrived {_ownWarps} times");
            if (travels && _partnerWarps != 0) throw new Exception("The partner arrived too, although they had stayed");
            if (travels && ReadPartner("alone" + turn) != Read(FileName(_role, "back" + turn))) throw new Exception($"The partner stands at {Read(FileName(_role, "back" + turn))}, not {ReadPartner("alone" + turn)}");
            if (!travels && (_ownWarps != 0 || _ownStolen != 0 || Vector3.Distance(stays, Local.transform.position) > 0.2f)) throw new Exception("Whoever stayed was made to arrive");
            Mark("tripped" + turn);
            yield return new WaitUntil(() => Partner("tripped" + turn));
            // One time the one who waits gives up, the other time the partner declines.
            if (travels == (turn == 1)) MP.Runtime.CrusadeSync.RespondToActiveProposal(accepted: false);
            yield return Within(4f, () => Waiting == null, "The wait goes on for one of them");
            yield return new WaitForSecondsRealtime(1.5f);
            if (Waiting != null) throw new Exception("The wait came back");
            Mark("over" + turn);
            yield return new WaitUntil(() => Partner("over" + turn));
        }
        // The gates are another place on the same map: nothing is loaded, the cult is only switched off for the host.
        if (_host)
        {
            EnterBuilding way = FindObjectsOfType<EnterBuilding>(true).First(d => d.Destination == FollowerLocation.DoorRoom);
            AccessTools.Method(way.GetType(), "OnTriggerEnter2D").Invoke(way, new object[] { Local.circleCollider2D });
            yield return Within(15f, () => PlayerFarming.Location == FollowerLocation.DoorRoom && !MMTransition.IsPlaying, "The host never got to the gates");
            yield return new WaitForSecondsRealtime(0.5f);
            Mark("atGates");
            int Leftovers() => Resources.FindObjectsOfTypeAll<Structure>().Count(s => s.gameObject.scene.IsValid() && s.Structure_Info != null && s.Structure_Info.Destroyed);
            int earlier = Leftovers();
            yield return new WaitUntil(() => Partner("workedAtGates"));
            yield return new WaitForSecondsRealtime(1f);
            MP.Log.Info($"[trial] cleared by the partner and still standing: {Leftovers()}, before {earlier}");
            if (Leftovers() > earlier) throw new Exception("What the partner cleared still stands here");
        }
        else
        {
            yield return new WaitUntil(() => Partner("atGates"));
            yield return WorkAlone();
            Mark("workedAtGates");
        }
        Mark("pass");
    }
}
