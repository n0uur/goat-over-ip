using System.Linq;
using MMBiomeGeneration;
using MMTools;
using UnityEngine;
using MP = GoatOverIP.Plugin.Plugin;

// Writes down which way both players look and what they play, on both screens, while the game walks them and over the cards.
public sealed partial class CoopTrial
{
    private string _facingLast;
    private float _walkedAt = -10f;

    private float? _walkingInto;
    private BiomeRoom _leftRoom;
    private bool _walkedIn;
    private string _facedWrong;
    private readonly float[] _wrongFor = new float[2], _frontFor = new float[2];

    // While the room walks them in, and as long as they then stand there.
    private void CheckWalkIn()
    {
        if (!(_walkingInto is float into) || BiomeGenerator.Instance?.CurrentRoom == null || BiomeGenerator.Instance.CurrentRoom == _leftRoom || LetterBox.IsPlaying) return;
        // The room changes in the dark, a moment before anybody is put into it.
        _walkedIn |= Local.GoToAndStopping || Remote.GoToAndStopping;
        if (!_walkedIn) return;
        PlayerFarming[] both = { Local, Remote };
        for (int i = 0; i < 2; i++)
        {
            string plays = Playing(both[i]) ?? "";
            bool moved = both[i].GoToAndStopping || plays.StartsWith("idle") || plays.StartsWith("run");
            bool wrong = moved && Mathf.Abs(Mathf.DeltaAngle(both[i].state.facingAngle, into)) > 100f;
            _wrongFor[i] = wrong ? _wrongFor[i] + Time.unscaledDeltaTime : 0f;
            if (_wrongFor[i] > 0.12f && _facedWrong == null)
                MP.Log.Info($"[trial] {_facedWrong = $"{(both[i].isLamb ? "The Lamb" : "The Goat")}{(both[i] == Local ? "" : " (partner)")} faces {both[i].state.facingAngle:F0} playing {plays} while walked towards {into:F0}"}");
        }
    }

    // Whom the cards circle at the seller's table for the first time.
    private string _readingFor;

    private void WatchFacing()
    {
        if (_role == null || Local == null || Remote == null || Local.Spine == null || Remote.Spine == null) return;
        // The walk begins while the screen is still fading in.
        CheckWalkIn();
        if (MMTransition.IsPlaying) return;
        if (_readingFor == null)
            foreach (PlayerFarming p in new[] { Local, Remote })
                if (Playing(p) == "cards/cards-loop") _readingFor = p.isLamb ? "Lamb" : "Goat";
        foreach (PlayerFarming p in new[] { Local, Remote })
        {
            bool away = Mathf.Repeat(p.state.facingAngle, 360f) > 45f && Mathf.Repeat(p.state.facingAngle, 360f) < 135f;
            int who = p.isLamb ? 0 : 1;
            _frontFor[who] = away && Playing(p) == "idle" && p.state.CURRENT_STATE == StateMachine.State.Idle ? _frontFor[who] + Time.unscaledDeltaTime : 0f;
            if (_frontFor[who] > 0.3f && _facedWrong == null) _facedWrong = $"{(p.isLamb ? "The Lamb" : "The Goat")} looks at the camera while facing away";
        }
        bool cards = Playing(Local)?.StartsWith("cards/") == true || Playing(Remote)?.StartsWith("cards/") == true;
        if (Local.GoToAndStopping || Remote.GoToAndStopping || cards || LetterBox.IsPlaying) _walkedAt = Time.realtimeSinceStartup;
        if (Time.realtimeSinceStartup - _walkedAt > 1.5f) return;
        string Of(PlayerFarming p) => $"{(p.isLamb ? "Lamb" : "Goat")}{(p == Local ? "*" : "")} {Playing(p)} {p.state.CURRENT_STATE} {Mathf.Round(Mathf.Repeat(p.state.facingAngle, 360f) / 45f) * 45f}{(p.GoToAndStopping ? " walks" : "")}";
        string now = string.Join(" | ", new[] { Local, Remote }.OrderBy(p => p.isLamb ? 0 : 1).Select(Of));
        if (now == _facingLast) return;
        _facingLast = now;
        MP.Log.Info($"[trial] face: {now}{(LetterBox.IsPlaying ? " [scene]" : "")}");
    }
}
