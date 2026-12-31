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

    private bool _heardEnd;
    private static bool HearsEnd => (bool)HarmonyLib.AccessTools.Method(typeof(AudioManager), "CurrentEventInstanceIsPlayingPath").Invoke(AudioManager.Instance,
        new[] { HarmonyLib.AccessTools.Field(typeof(AudioManager), "currentMusicInstance").GetValue(AudioManager.Instance), "event:/music/game_over/game_over" });

    // One bonus for both. Kills are counted on the host, and whoever is hit ends it.
    private IEnumerator ShareFleece()
    {
        float Bonus() => PlayerFleeceManager.GetWeaponDamageMultiplier();
        int before = DataManager.Instance.PlayerFleece;
        DataManager.Instance.PlayerFleece = (int)PlayerFleeceManager.FleeceType.Gold;
        yield return new WaitForSecondsRealtime(1.5f);
        Mark("fleeceOn");
        yield return new WaitUntil(() => Partner("fleeceOn"));
        if (_host) PlayerFleeceManager.ResetDamageModifier();
        yield return Within(4f, () => Bonus() == 0f, $"The bonus begins at {Bonus()}");
        Mark("fleeceZero");
        yield return new WaitUntil(() => Partner("fleeceZero"));
        // Both games notice each of three kills, as they do when an enemy falls on both screens.
        for (int kill = 0; kill < 3; kill++) PlayerFleeceManager.IncrementDamageModifier();
        yield return new WaitForSecondsRealtime(1.5f);
        MP.Log.Info($"[trial] fleece after three kills: {Bonus():F2}");
        if (Mathf.Abs(Bonus() - 0.15f) > 0.001f) throw new Exception($"Three kills are worth {Bonus():F2}");
        Mark("fleeceUp");
        yield return new WaitUntil(() => Partner("fleeceUp"));
        if (!_host) PlayerFleeceManager.ResetDamageModifier();
        yield return Within(4f, () => Bonus() == 0f, "The guest was hit, and the bonus stays");
        yield return new WaitForSecondsRealtime(1.5f);
        MP.Log.Info($"[trial] fleece after a hit: {Bonus():F2}");
        if (Bonus() != 0f) throw new Exception("The bonus came back after a hit");
        Mark("fleeceDown");
        yield return new WaitUntil(() => Partner("fleeceDown"));
        DataManager.Instance.PlayerFleece = before;
    }

    private IEnumerator FilmDeath(string name)
    {
        CameraFollowTarget camera = CameraFollowTarget.Instance;
        float start = Time.realtimeSinceStartup, next = 0f;
        _closest = Mathf.Abs(camera.transform.position.z);
        var steps = new System.Text.StringBuilder();
        while (camera != null && Time.realtimeSinceStartup - start < 6f)
        {
            float at = Time.realtimeSinceStartup - start;
            _heardEnd |= HearsEnd;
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
        yield return ShareFleece();
        _fighting = true;
        if (!_host) yield return TakeDeadlyHit();
        yield return new WaitUntil(() => (_host ? Remote : Local).IsKnockedOut);
        Mark("clientFell");
        yield return new WaitUntil(() => Partner("clientFell"));
        yield return Hold(1.3f);
        if (_host) yield return TakeDeadlyHit();
        else yield return new WaitUntil(() => Remote.IsKnockedOut || Remote.state.CURRENT_STATE == StateMachine.State.GameOver || LetterBox.IsPlaying);
        yield return FilmDeath("together");
        MP.Log.Info($"[trial] game over music: {_heardEnd}");
        if (!_heardEnd) throw new Exception("The game over music does not play");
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
