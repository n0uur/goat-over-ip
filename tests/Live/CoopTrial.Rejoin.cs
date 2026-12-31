using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using GoatOverIP.Core.Session;
using MMBiomeGeneration;
using MMTools;
using UnityEngine;
using MP = GoatOverIP.Plugin.Plugin;

// GOIP_COOP_ONLY=rejoin: the guest comes back in the middle of a fight, and once more when it is over. What was broken stays broken.
public sealed partial class CoopTrial
{
    private static IEnumerable<Health> Breakables() => Health.neutralTeam.Where(one => one != null && one.HP > 0f && one.gameObject.activeInHierarchy && !one.isPlayer &&
        one.GetComponent<UnitObject>() == null && one.GetComponentInParent<DeadBodySliding>() == null && !one.GetComponentsInParent<MonoBehaviour>().Any(part => part != null && part.GetType().Name.StartsWith("Trap", StringComparison.Ordinal)));

    private static List<string> Standing() => Breakables().Select(one => $"{one.name.Replace("(Clone)", "").Trim()}@{one.transform.position.x:F1},{one.transform.position.y:F1}")
        .OrderBy(one => one, StringComparer.Ordinal).ToList();

    private static int EnemiesLeft() => Health.team2.Count(one => one != null && one.HP > 0f && one.gameObject.activeInHierarchy && one.GetComponent<UnitObject>() != null);

    private void Smash(Health thing) => thing.DealDamage(999f, Local.gameObject, thing.transform.position, false, Health.AttackTypes.Melee, true);

    private static string Performs(PlayerFarming who) => who.Spine.AnimationState?.GetCurrent(0)?.Animation?.Name;

    private IEnumerator ComeBack(string turn, bool fight)
    {
        yield return new WaitForSecondsRealtime(1.5f);
        // Each breaks some.
        List<Health> things = Breakables().OrderBy(one => one.transform.position.x).ThenBy(one => one.transform.position.y).ToList();
        for (int i = _host ? 0 : 1; i < Mathf.Min(things.Count, 12); i += 2)
        {
            if (things[i] != null && things[i].HP > 0f) Smash(things[i]);
            yield return new WaitForSecondsRealtime(0.1f);
        }
        yield return new WaitForSecondsRealtime(1.5f);
        MP.Log.Info($"[trial] {turn}: {things.Count} things stood here, {Standing().Count} still do, {EnemiesLeft()} enemies");
        yield return Both("broke" + turn, string.Join(";", Standing()));
        if (ReadPartner("broke" + turn) != string.Join(";", Standing())) MP.Log.Info($"[trial] {turn}: the room differs already before leaving");
        if (fight && EnemiesLeft() == 0) throw new Exception("There is nobody to fight");

        if (_host)
        {
            yield return new WaitUntil(() => !MP.Runtime.Session.HasRemotePlayers);
            // More while the guest is away.
            foreach (Health one in Breakables().OrderByDescending(one => one.transform.position.x).Take(4).ToList()) Smash(one);
            if (fight)
                Health.team2.First(one => one != null && one.HP > 0f && one.gameObject.activeInHierarchy && one.GetComponent<UnitObject>() != null)
                    .DealDamage(9999f, Local.gameObject, Local.transform.position, false, Health.AttackTypes.Melee, true);
            bool frozen = false;
            yield return new WaitUntil(() => MP.Runtime.Session.HasRemotePlayers);
            while (!Partner("arrived" + turn))
            {
                frozen |= Performs(Local) == "spawn-goat";
                yield return null;
            }
            MP.Log.Info($"[trial] {turn}: the Lamb stood still to summon: {frozen}, {EnemiesLeft()} enemies left");
            if (frozen == fight) throw new Exception(fight ? "The Lamb is held in the middle of a fight" : "The Lamb does not summon the Goat");
        }
        else
        {
            MP.Runtime.Disconnect("Trial");
            MP.Runtime.StartClient(MP.Options.AutoIp, MP.Options.AutoPort);
            yield return new WaitUntil(() => MP.Runtime.Session.Phase == ConnectionPhase.InGame && Local != null && Remote != null && !MMTransition.IsPlaying);
            yield return null;
            float since = Time.realtimeSinceStartup, wait = 0f, moved = 0f;
            Vector3 from = Local.transform.position;
            // The game gives the controls back on entering a room, and they are gone again a frame later.
            int free = 0, dark = 0;
            while (!MP.Runtime.Arrival.Over && Time.realtimeSinceStartup < since + 40f)
            {
                bool comes = Performs(Local) == "respawn-fast-goat";
                if (Local.state.CURRENT_STATE == StateMachine.State.Idle || Local.state.CURRENT_STATE == StateMachine.State.Moving)
                {
                    if (MMTransition.IsPlaying || Local.GoToAndStopping) dark++;
                    else free++;
                }
                if (!comes) moved = Mathf.Max(moved, Vector2.Distance(Local.transform.position, from));
                if (comes && wait == 0f)
                {
                    wait = Time.realtimeSinceStartup - since;
                    yield return new WaitForSecondsRealtime(0.6f);
                    Shot("drop" + turn);
                }
                yield return null;
            }
            MP.Log.Info($"[trial] {turn}: came down after {wait:F2} s, was free for {free} frames and {dark} behind the dark screen, moved {moved:F2}, all over after {Time.realtimeSinceStartup - since:F2} s, untouchable still {Local.health.untouchable}");
            if (wait == 0f) throw new Exception("The Goat simply appeared");
            if (free > 4) throw new Exception("The Goat could walk about unseen");
            if (wait > 5f) throw new Exception($"It took {wait:F1} s until the Goat came down");
            yield return new WaitForSecondsRealtime(0.3f);
            // An enemy may be quicker, and whoever was hit is safe for a moment.
            for (float end = Time.realtimeSinceStartup + 6f; Local.state.CURRENT_STATE != StateMachine.State.Idle && Local.state.CURRENT_STATE != StateMachine.State.InActive && Time.realtimeSinceStartup < end;) yield return null;
            for (float end = Time.realtimeSinceStartup + 4f; Local.health.untouchable && Time.realtimeSinceStartup < end;) yield return null;
            if (Local.health.untouchable || Local.state.CURRENT_STATE == StateMachine.State.InActive) throw new Exception($"Not itself after arriving: {Local.state.CURRENT_STATE}, untouchable {Local.health.untouchable}");
            Mark("arrived" + turn);
        }
        yield return new WaitForSecondsRealtime(4f);
        List<string> here = Standing();
        yield return Both("stand" + turn, string.Join(";", here));
        string[] there = ReadPartner("stand" + turn).Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
        string[] more = here.Except(there).ToArray(), less = there.Except(here).ToArray();
        MP.Log.Info($"[trial] {turn}: {here.Count} things stand here, {there.Length} there; only here {string.Join(" ", more)}; only there {string.Join(" ", less)}; items lying about {FindObjectsOfType<PickUp>().Length}");
        Shot("back" + turn);
        // Whoever fell while the guest was away has left one here only for the host.
        MP.Log.Info($"[trial] {turn}: bodies of enemies: {string.Join(" ", FindObjectsOfType<DeadBodySliding>().Select(one => $"{one.name}/{one.GetComponentInChildren<Health>()?.name}@{one.transform.position.x:F1},{one.transform.position.y:F1}"))}");
        int enemies = EnemiesLeft();
        yield return Both("enemies" + turn, enemies.ToString());
        MP.Log.Info($"[trial] {turn}: {enemies} enemies here, {ReadPartner("enemies" + turn)} there");
        if (enemies.ToString() != ReadPartner("enemies" + turn) || fight && enemies == 0) throw new Exception($"{enemies} enemies here, {ReadPartner("enemies" + turn)} there");
        yield return Both("compared" + turn);
        if (more.Length > 0 || less.Length > 0) throw new Exception($"{more.Length} things stand only here, {less.Length} only there");
    }

    private IEnumerator ComeBackTwice()
    {
        yield return ComeBack("fight", fight: true);
        _reading = true;
        yield return Clear(BiomeGenerator.Instance, 0);
        yield return ComeBack("calm", fight: false);
    }
}
