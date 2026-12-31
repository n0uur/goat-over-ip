using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using GoatOverIP.Plugin.Runtime;
using HarmonyLib;
using MMBiomeGeneration;
using UnityEngine;
using UnityEngine.AddressableAssets;
using MP = GoatOverIP.Plugin.Plugin;

// GOIP_COOP_ONLY=heads: the golden head that drops on players hunts and lands in the same places on both screens.
public sealed partial class CoopTrial
{
    // The head has no address of its own. This is a piece of a room it hangs in, which is loaded and never placed.
    private const string HeadRoom = "Assets/src/MMGeneration/Room Generation/Island Pieces/Encounters Dungeon 1/Combat 5x9/2_1_dropper_bats_worms_done.prefab";

    private static IEnumerator SpawnHead(Vector3 at, Transform parent, Action<EnemyDropper> done)
    {
        var loading = Addressables.LoadAssetAsync<GameObject>(HeadRoom);
        yield return loading;
        EnemyDropper model = loading.Result == null ? null : loading.Result.GetComponentInChildren<EnemyDropper>(true);
        if (model == null) throw new Exception("There is no head to drop");
        EnemyDropper head = Instantiate(model, at, Quaternion.identity, parent);
        head.gameObject.SetActive(true);
        done(head);
    }

    private IEnumerator StompHead(BiomeGenerator biome)
    {
        yield return WalkTo(biome, room => !room.Completed && room != biome.CurrentRoom);
        yield return new WaitForSecondsRealtime(2f);
        Vector3 middle = (_host ? Local : Remote).transform.position;
        Mark("middle", $"{middle.x:F1},{middle.y:F1}");
        yield return new WaitUntil(() => Partner("middle"));
        float[] agreed = Read(FileName("Host", "middle")).Split(',').Select(part => float.Parse(part, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        middle = new Vector3(agreed[0], agreed[1]);
        EnemyDropper head = null;
        yield return SpawnHead(middle, biome.CurrentRoom.GameObject.transform, one => head = one);
        yield return Both("headHere");
        var state = AccessTools.FieldRefAccess<EnemyDropper, EnemyDropper.DropperState>("dropperState");
        var landings = new List<string>();
        var states = new List<string>();
        EnemyDropper.DropperState before = EnemyDropper.DropperState.asleep;
        float apart = 0f;
        for (float end = Time.realtimeSinceStartup + 25f; Time.realtimeSinceStartup < end;)
        {
            // Each runs around on their own side, so that the nearest player keeps changing.
            float turn = Time.realtimeSinceStartup * (_host ? 1.1f : 0.8f);
            Local.transform.position = middle + new Vector3((_host ? -1.5f : 1.5f) + Mathf.Cos(turn) * 1.5f, Mathf.Sin(turn) * 1.5f);
            Local.health.HP = Local.health.totalHP;
            if (head == null) throw new Exception("The head went away");
            EnemyDropper.DropperState now = state(head);
            if (now != before)
            {
                states.Add(now.ToString());
                if (now == EnemyDropper.DropperState.locked) landings.Add($"{head.transform.position.x:F2},{head.transform.position.y:F2}");
                if (now == EnemyDropper.DropperState.locked && landings.Count == 2) Shot("head");
                before = now;
            }
            yield return null;
        }
        MP.Log.Info($"[trial] head: {string.Join(" ", states)}");
        MP.Log.Info($"[trial] landings: {string.Join(" ", landings)}");
        Mark("landings", string.Join(";", landings));
        yield return new WaitUntil(() => Partner("landings"));
        string[] here = landings.ToArray(), there = ReadPartner("landings").Split(';');
        // The last one may fall into the moment the watching ends.
        if (Math.Min(here.Length, there.Length) < 3 || Math.Abs(here.Length - there.Length) > 1) throw new Exception($"{here.Length} landings here, {there.Length} there");
        for (int i = 0; i < Math.Min(here.Length, there.Length); i++)
            if (here[i] != there[i]) throw new Exception($"Landing {i}: {here[i]} here, {there[i]} there");

        // A guest who comes back into the cleared room must not meet one.
        Destroy(head.gameObject);
        yield return Both("headGone");
        EnemyDropper late = null;
        if (!_host)
        {
            yield return SpawnHead(middle, null, one => late = one);
            DontDestroyOnLoad(late.gameObject);
            yield return new WaitForSecondsRealtime(1f);
        }
        yield return Rejoin();
        if (!_host)
        {
            yield return Within(6f, () => late == null, "The head still hunts somebody who comes later");
            MP.Log.Info("[trial] the head left the cleared room");
        }
        yield return Both("headEnd");
    }
}
