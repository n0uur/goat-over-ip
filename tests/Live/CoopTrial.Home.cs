using System.Linq;
using GoatOverIP.Plugin.Runtime;
using MMTools;
using UnityEngine;
using MP = GoatOverIP.Plugin.Plugin;

// Films every rise from the circle at home: what is painted black, and since when. The first one of the host is the game's own.
public sealed partial class CoopTrial
{
    private int _rises;
    private float _riseAt = -1f, _nextRisePicture;
    private string _riseLast, _riser, _riseWrong;
    private float _riseBlack;

    private void WatchRise()
    {
        PlayerFarming rising = PlayerFarming.players.FirstOrDefault(p => p != null && p.Spine != null && Playing(p) == "warp-in-up");
        if (_riseAt < 0f)
        {
            if (rising == null || MMTransition.IsPlaying && !LetterBox.IsPlaying) return;
            _riseAt = Time.realtimeSinceStartup;
            _nextRisePicture = 0f;
            _riseLast = null;
            _riseBlack = 0f;
            _rises++;
        }
        float at = Time.realtimeSinceStartup - _riseAt;
        if (at > 4.5f)
        {
            _riseAt = -1f;
            MP.Log.Info($"[trial] rise {_rises}: {_riser} was black for {_riseBlack:F2} s");
            if (_riseBlack < 0.9f || _riseBlack > 1.5f) _riseWrong = $"{_riser} was black for {_riseBlack:F2} s when coming home, not 1.15";
            return;
        }
        if (rising != null)
        {
            _riser = rising.isLamb ? "The Lamb" : "The Goat";
            if (rising.Spine.CustomMaterialOverride.Values.Any(m => m != null && m.name.Contains("WarpIn")) && rising.Spine.GetComponent<MeshRenderer>().enabled) _riseBlack += Time.deltaTime;
        }
        Interaction_BaseTeleporter circle = Interaction_BaseTeleporter.Instance;
        string now = $"overlay={circle?.BlackWhiteOverlay?.activeInHierarchy} " + string.Join(" ", PlayerFarming.players.Where(p => p != null && p.Spine != null).Select(p =>
        {
            var body = p.Spine.GetComponent<MeshRenderer>();
            string paint = string.Join("+", p.Spine.CustomMaterialOverride.Select(m => $"{m.Key?.name}>{m.Value?.name}"));
            return $"{(p.isLamb ? "Lamb" : "Goat")}[{Playing(p)} {p.state.CURRENT_STATE} shown={body.enabled && !body.forceRenderingOff} paint={paint} uses={body.sharedMaterial?.name}]";
        }));
        if (now != _riseLast) MP.Log.Info($"[trial] rise {_rises} {at:F2}: {_riseLast = now}");
        if (at < _nextRisePicture || _dir == null) return;
        ScreenCapture.CaptureScreenshot(FileName(_role ?? "own", $"rise{_rises}-{_nextRisePicture:F1}.png"));
        _nextRisePicture += 0.3f;
    }
}
