using System;
using System.Collections;
using Lamb.UI.DeathScreen;
using MMTools;
using UnityEngine;
using MP = GoatOverIP.Plugin.Plugin;

// How the camera closes in on the last one to fall. GOIP_COOP_ONLY=death lets the host die alone, which is the game's own scene.
public sealed partial class CoopTrial
{
    private float _closest;

    private IEnumerator FilmDeath(string name)
    {
        CameraFollowTarget camera = CameraFollowTarget.Instance;
        float start = Time.realtimeSinceStartup, next = 0f;
        _closest = Mathf.Abs(camera.transform.position.z);
        var steps = new System.Text.StringBuilder();
        while (camera != null && Time.realtimeSinceStartup - start < 6f)
        {
            float at = Time.realtimeSinceStartup - start;
            _closest = Mathf.Min(_closest, Mathf.Abs(camera.transform.position.z));
            if (at >= next)
            {
                PlayerFarming lamb = PlayerFarming.players.Count > 0 ? PlayerFarming.players[0] : null;
                steps.Append($"\n  {at:F1}: height {Mathf.Abs(camera.transform.position.z):F1} distance {camera.distance:F1}>{camera.targetDistance:F1} targets={camera.targets.Count} time={Time.timeScale:F2} {Playing(lamb)}/{lamb?.state.CURRENT_STATE}");
                ScreenCapture.CaptureScreenshot(FileName(_role, $"death-{name}-{next:F1}.png"));
                next += 0.3f;
            }
            UIDeathScreenOverlayController results = UnityEngine.Object.FindObjectOfType<UIDeathScreenOverlayController>();
            if (results != null) break;
            yield return null;
        }
        MP.Log.Info($"[trial] death {name}, closest {_closest:F1}:{steps}");
    }

    // GOIP_COOP_ONLY=fall: both, the Goat first.
    private IEnumerator DieTogether()
    {
        // The game wakes everyone twice after a room is cleared.
        yield return Hold(4.5f);
        _fighting = true;
        if (!_host) yield return TakeDeadlyHit();
        yield return new WaitUntil(() => (_host ? Remote : Local).IsKnockedOut);
        Mark("clientFell");
        yield return new WaitUntil(() => Partner("clientFell"));
        yield return Hold(1.3f);
        if (_host) yield return TakeDeadlyHit();
        else yield return new WaitUntil(() => Remote.IsKnockedOut || Remote.state.CURRENT_STATE == StateMachine.State.GameOver || LetterBox.IsPlaying);
        yield return FilmDeath("together");
        if (_closest > 5f) throw new Exception($"The camera does not close in on the last death: {_closest:F1} away");
        Mark("pass");
    }

    private IEnumerator DieAlone()
    {
        if (!_host)
        {
            MP.Runtime.Disconnect("Trial");
            // Or it would join again by itself.
            HarmonyLib.AccessTools.PropertySetter(MP.Options.GetType(), "AutoRole").Invoke(MP.Options, new object[] { GoatOverIP.Core.Session.SessionRole.None });
            Mark("pass");
            yield break;
        }
        yield return new WaitUntil(() => !MP.Runtime.Session.HasRemotePlayers);
        yield return new WaitForSecondsRealtime(2f);
        PlayerFarming lamb = PlayerFarming.Instance;
        for (int hit = 0; hit < 20 && lamb.health.HP > 0f; hit++)
        {
            lamb.health.enabled = true;
            lamb.health.invincible = lamb.health.untouchable = false;
            lamb.health.BlueHearts = lamb.health.BlackHearts = lamb.health.SpiritHearts = 0f;
            lamb.health.HP = 1f;
            lamb.health.DealDamage(5f, lamb.gameObject, lamb.transform.position, false, Health.AttackTypes.Melee, true);
            if (lamb.health.HP <= 0f) break;
            yield return new WaitForSecondsRealtime(0.3f);
        }
        yield return FilmDeath("alone");
        Mark("pass");
    }
}
