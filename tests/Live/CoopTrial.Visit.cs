using System;
using System.Collections;
using System.Linq;
using MMTools;
using UnityEngine;
using MP = GoatOverIP.Plugin.Plugin;

// GOIP_COOP_ONLY=visit: one is in another place already when the other comes. Only the visitor walks in.
public sealed partial class CoopTrial
{
    private IEnumerator GoTo(string scene)
    {
        MMTransition.Play(MMTransition.TransitionType.ChangeRoomWaitToResume, MMTransition.Effect.BlackFade, scene, 1f, string.Empty, null);
        yield return new WaitForSecondsRealtime(1.5f);
        yield return Within(40f, () => UnityEngine.SceneManagement.SceneManager.GetActiveScene().name == scene && PlayerFarming.Location != FollowerLocation.None && !MMTransition.IsPlaying && Local != null && Remote != null,
            $"Never got to {scene}");
    }

    private IEnumerator Visits()
    {
        yield return ThroughTheCircle(hostGoes: true);
        yield return ThroughTheCircle(hostGoes: false);
        int turn = 0;
        foreach (string scene in new[] { "Hub-Shore", "Dungeon Ratau Home" })
            foreach (bool hostVisits in new[] { true, false })
                yield return Visit($"{turn++}", scene, visits: _host == hostVisits);
    }

    // Down into the circle at home, a look at the map, and up again. The other stands by.
    private IEnumerator ThroughTheCircle(bool hostGoes)
    {
        string turn = hostGoes ? "host" : "guest";
        bool goes = _host == hostGoes;
        Interaction_BaseTeleporter circle = Interaction_BaseTeleporter.Instance;
        yield return Within(20f, () => !LetterBox.IsPlaying && Local.state.CURRENT_STATE == StateMachine.State.Idle, "Not free before the circle");
        Local.transform.position = circle.transform.position + (goes ? new Vector3(0f, -1.5f) : new Vector3(4f, -2f));
        CameraFollowTarget.Instance.SnapTo(Local.transform.position);
        yield return new WaitForSecondsRealtime(1f);
        yield return Both("circle" + turn);
        if (goes)
        {
            circle.OnInteract(Local.state);
            Lamb.UI.UIWorldMapMenuController map = null;
            yield return Within(20f, () => (map = FindObjectOfType<Lamb.UI.UIWorldMapMenuController>()) != null && !map.IsShowing, "The map does not open");
            yield return new WaitForSecondsRealtime(1.5f);
            map.OnCancelButtonInput();
            yield return Within(20f, () => !LetterBox.IsPlaying && Local.state.CURRENT_STATE == StateMachine.State.Idle, "The traveller does not come back");
            Mark("circled" + turn);
            yield return Both("circleSeen" + turn);
            yield break;
        }
        int down = 0, downSeen = 0, downBlack = 0, up = 0, upBlack = 0;
        while (!Partner("circled" + turn))
        {
            string plays = Playing(Remote);
            Spine.TrackEntry track = Remote.Spine.AnimationState?.GetCurrent(0);
            bool black = Remote.Spine.CustomMaterialOverride.Count > 0;
            bool seen = Remote.Spine.TryGetComponent(out MeshRenderer body) && body.enabled && !body.forceRenderingOff;
            if (plays == "warp-out-down" && !track.IsComplete)
            {
                down++;
                if (seen) downSeen++;
                if (black && ++downBlack == 5) Shot("sinks-" + turn);
            }
            else if (plays == "warp-in-up")
            {
                up++;
                if (black && ++upBlack == 5) Shot("rises-" + turn);
            }
            yield return null;
        }
        MP.Log.Info($"[trial] {turn} through the circle: sinking {down} frames, seen {downSeen}, black {downBlack}; rising {up}, black {upBlack}; left black {Remote.Spine.CustomMaterialOverride.Count}");
        yield return Both("circleSeen" + turn);
        if (down == 0 || downSeen < down * 0.9f || downBlack < 5) throw new Exception($"The {turn} is not seen sinking: {down} frames, seen {downSeen}, black {downBlack}");
        if (up == 0 || upBlack < 5) throw new Exception($"The {turn} is not seen rising: {up} frames, black {upBlack}");
    }

    private IEnumerator Visit(string turn, string scene, bool visits)
    {
        yield return Both("visit" + turn);
        if (!visits)
        {
            yield return GoTo(scene);
            yield return Within(20f, () => !LetterBox.IsPlaying && !Local.GoToAndStopping && Local.state.CURRENT_STATE == StateMachine.State.Idle, "The first one's walk-in does not end");
            // Off the way in.
            Local.transform.position += new Vector3(3f, 1.5f);
            yield return new WaitForSecondsRealtime(1.5f);
            Vector3 stays = Local.transform.position;
            Mark("there" + turn, $"{stays.x:F2},{stays.y:F2}");
            float moved = 0f;
            int walked = 0, barred = 0;
            while (!Partner("visited" + turn))
            {
                moved = Mathf.Max(moved, Vector2.Distance(Local.transform.position, stays));
                if (Local.GoToAndStopping) walked++;
                if (LetterBox.IsPlaying) barred++;
                yield return null;
            }
            float apart = Vector2.Distance(Remote.transform.position, Place(ReadPartner("visited" + turn)));
            MP.Log.Info($"[trial] visited in {scene}: moved {moved:F2}, walked {walked} frames, black bars {barred} frames, visitor {apart:F2} off, shown {Remote.gameObject.activeInHierarchy}");
            Shot("visited" + turn);
            if (moved > 0.2f || walked > 0 || barred > 0) throw new Exception($"Being visited in {scene} moved this player by {moved:F2}, walked {walked}, bars {barred}");
            if (apart > 0.5f || !Remote.gameObject.activeInHierarchy) throw new Exception($"The visitor stands {apart:F2} off in {scene}");
        }
        else
        {
            yield return new WaitUntil(() => Partner("there" + turn));
            Vector3 there = Place(ReadPartner("there" + turn));
            // From the first moment there is something to see.
            MMTransition.Play(MMTransition.TransitionType.ChangeRoomWaitToResume, MMTransition.Effect.BlackFade, scene, 1f, string.Empty, null);
            yield return new WaitForSecondsRealtime(1.5f);
            yield return Within(40f, () => UnityEngine.SceneManagement.SceneManager.GetActiveScene().name == scene && LetterBox.IsPlaying && Local != null && Remote != null, $"No walk-in to {scene}");
            float off = 0f, begun = Time.realtimeSinceStartup;
            Vector3 entrance = Local.transform.position;
            bool pictured = false;
            float farthest = 0f;
            for (float free = 0f; free < 1f; free = !LetterBox.IsPlaying && !Local.GoToAndStopping && Local.state.CURRENT_STATE == StateMachine.State.Idle && !MMTransition.IsPlaying ? free + Time.unscaledDeltaTime : 0f)
            {
                if (Time.realtimeSinceStartup > begun + 25f) throw new Exception($"The walk-in to {scene} does not end: {Local.state.CURRENT_STATE} walking {Local.GoToAndStopping} bars {LetterBox.IsPlaying}");
                off = Mathf.Max(off, Vector2.Distance(Remote.transform.position, there));
                farthest = Mathf.Max(farthest, Vector2.Distance(Local.transform.position, entrance));
                if (!pictured && Local.GoToAndStopping && Vector2.Distance(Local.transform.position, entrance) > 1f)
                {
                    pictured = true;
                    Shot("visiting" + turn);
                }
                yield return null;
            }
            MP.Log.Info($"[trial] visiting {scene}: walked in {farthest:F2}, the partner was up to {off:F2} from where they are");
            if (farthest < 1f) throw new Exception($"Nobody walked into {scene}");
            if (off > 0.5f) throw new Exception($"The partner was shown {off:F2} from where they stand in {scene}");
            Mark("visited" + turn, $"{Local.transform.position.x:F2},{Local.transform.position.y:F2}");
        }
        yield return Both("visitSeen" + turn);
        yield return GoTo("Base Biome 1");
        yield return Within(25f, () => !LetterBox.IsPlaying && Local.state.CURRENT_STATE == StateMachine.State.Idle && !Local.GoToAndStopping, "The way home does not end");
        yield return new WaitForSecondsRealtime(1f);
    }

    private static Vector3 Place(string text)
    {
        float[] at = text.Split(',').Select(one => float.Parse(one, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        return new Vector3(at[0], at[1]);
    }
}
