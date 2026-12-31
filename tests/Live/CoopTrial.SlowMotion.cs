using System;
using System.Collections;
using HarmonyLib;
using UnityEngine;
using MP = GoatOverIP.Plugin.Plugin;

// One player holds the curse button, and both worlds have to slow down and to recover.
public sealed partial class CoopTrial
{
    private static bool _holdsCurse;
    private static int _pressedAt = -1, _releasedAt = -1;

    private static void CurseHeld(PlayerFarming __0, ref bool __result) => __result |= _holdsCurse && __0 == Local;
    private static void CurseDown(PlayerFarming __0, ref bool __result) => __result |= Time.frameCount == _pressedAt && __0 == Local;
    private static void CurseUp(PlayerFarming __0, ref bool __result) => __result |= Time.frameCount == _releasedAt && __0 == Local;

    // The trial switches all controllers off, and casting asks for the one that was used last.
    private static void AnyController(ref Rewired.Controller __result) => __result ??= Rewired.ReInput.controllers.Keyboard;

    // Null while filming, then empty or what was wrong.
    private string _castFilm;

    // Every animation the caster begins on this screen. One cast is one animation, on both.
    private IEnumerator FilmCast(string turn, PlayerFarming caster)
    {
        var begun = new System.Collections.Generic.List<string>();
        Spine.TrackEntry last = caster.Spine.AnimationState.GetCurrent(0);
        float lastTime = last?.TrackTime ?? 0f, end = Time.realtimeSinceStartup + 2f;
        bool cast = false;
        while (Time.realtimeSinceStartup < end)
        {
            yield return null;
            cast |= caster.state.CURRENT_STATE == StateMachine.State.Casting;
            Spine.TrackEntry now = caster.Spine.AnimationState.GetCurrent(0);
            if (now != null && (now != last || now.TrackTime < lastTime)) begun.Add(now.Animation.Name);
            last = now;
            lastTime = now?.TrackTime ?? 0f;
        }
        MP.Log.Info($"[trial] {turn} casts, seen here: {string.Join(" > ", begun)}");
        _castFilm = !cast ? $"The cast of the {turn} was not seen" : begun.Count > 4 ? $"The cast of the {turn} began {begun.Count} animations: {string.Join(" > ", begun)}" : string.Empty;
    }

    private IEnumerator SlowMotion(bool hostAims)
    {
        string turn = hostAims ? "host" : "guest";
        bool aims = _host == hostAims;
        var harmony = new Harmony("com.n0uur.goatoverip.trial.curse");
        Type gameplay = typeof(RewiredGameplayInputSource);
        harmony.Patch(AccessTools.Method(gameplay, "GetCurseButtonHeld"), postfix: new HarmonyMethod(typeof(CoopTrial), nameof(CurseHeld)));
        harmony.Patch(AccessTools.Method(gameplay, "GetCurseButtonDown"), postfix: new HarmonyMethod(typeof(CoopTrial), nameof(CurseDown)));
        harmony.Patch(AccessTools.Method(gameplay, "GetCurseButtonUp"), postfix: new HarmonyMethod(typeof(CoopTrial), nameof(CurseUp)));
        foreach (var method in AccessTools.GetDeclaredMethods(typeof(GeneralInputSource)))
            if (method.Name == "GetLastActiveController") harmony.Patch(method, postfix: new HarmonyMethod(typeof(CoopTrial), nameof(AnyController)));
        PlayerSpells spells = (aims ? Local : Remote).playerSpells;
        Mark("aimReady-" + turn);
        yield return new WaitUntil(() => Partner("aimReady-" + turn));
        yield return new WaitForSecondsRealtime(1f);
        if (Time.timeScale < 1f) throw new Exception($"Slow before anybody aims: {Time.timeScale}");

        if (aims)
        {
            if (!EquipmentManager.GetCurseData(Local.currentCurse).CanAim) throw new Exception($"{Local.currentCurse} cannot be aimed");
            Local.playerSpells.faithAmmo.Ammo = Local.playerSpells.faithAmmo.Total;
            _pressedAt = Time.frameCount + 1;
            _holdsCurse = true;
        }
        float end = Time.realtimeSinceStartup + 4f;
        while (Time.timeScale != spells.SlowMotionSpeed)
        {
            if (Time.realtimeSinceStartup > end)
                throw new Exception($"{turn} aims, but this world runs at {Time.timeScale}. Local: {Local.state.CURRENT_STATE}, partner: {Remote.state.CURRENT_STATE}");
            yield return null;
        }
        Mark("aimSlow-" + turn);
        yield return new WaitUntil(() => Partner("aimSlow-" + turn));

        // Game time against real time, so that single fast frames count too.
        float game = Time.time, real = Time.realtimeSinceStartup;
        yield return new WaitForSecondsRealtime(1.5f);
        float pace = (Time.time - game) / (Time.realtimeSinceStartup - real);
        MP.Log.Info($"[trial] {turn} aims {spells.playerFarming.currentCurse}: this world ran at {pace:F2}, wanted {spells.SlowMotionSpeed:F2}");
        ScreenCapture.CaptureScreenshot(FileName(_role, $"aim-{turn}.png"));
        if (Mathf.Abs(pace - spells.SlowMotionSpeed) > 0.05f) throw new Exception($"{turn} aims: ran at {pace:F2} instead of {spells.SlowMotionSpeed:F2}");
        Mark("aimMeasured-" + turn);
        yield return new WaitUntil(() => Partner("aimMeasured-" + turn));

        if (aims)
        {
            _releasedAt = Time.frameCount + 1;
            _holdsCurse = false;
        }
        MP.Runtime.StartCoroutine(FilmCast(turn, spells.playerFarming));
        end = Time.realtimeSinceStartup + 3f;
        while (Time.timeScale < 1f)
        {
            if (Time.realtimeSinceStartup > end) throw new Exception($"Still slow after the aim: {Time.timeScale}. Local: {Local.state.CURRENT_STATE}, partner: {Remote.state.CURRENT_STATE}");
            yield return null;
        }
        yield return new WaitUntil(() => _castFilm != null);
        string film = _castFilm;
        _castFilm = null;
        if (film.Length > 0) throw new Exception(film);
        if (Time.timeScale < 1f) throw new Exception($"Slow again after the aim: {Time.timeScale}");
        harmony.UnpatchSelf();
        Mark("aimed-" + turn);
        yield return new WaitUntil(() => Partner("aimed-" + turn));
    }
}
