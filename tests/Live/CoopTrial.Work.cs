using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using HarmonyLib;
using UnityEngine;
using MP = GoatOverIP.Plugin.Plugin;

// GOIP_COOP_ONLY=work: what stands near a player is shown by where that player is, and the partner is seen working in time with the blows.
public sealed partial class CoopTrial
{
    private readonly List<long> _swings = new List<long>();
    private readonly List<string> _workPlayed = new List<string>();
    private PlayerFarming _watchWork;
    private float _swingAt;

    // Both windows run on one computer, so its clock can compare them.
    private void NoteSwings()
    {
        if (_watchWork == null || _watchWork.Spine == null) return;
        var track = _watchWork.Spine.AnimationState?.GetCurrent(0);
        string name = track?.Animation?.Name;
        if (name == null) return;
        if (_workPlayed.Count == 0 || _workPlayed[_workPlayed.Count - 1] != name)
        {
            _workPlayed.Add(name);
            _swingAt = 0f;
        }
        if (!name.StartsWith("actions/")) return;
        float at = track.TrackTime % track.Animation.Duration;
        if (at < _swingAt) _swings.Add(DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond);
        _swingAt = at;
    }

    // Devotion that flies into the shrine and out of it, given and taken by either of them.
    private IEnumerator Orbs()
    {
        if (_host && BuildingShrine.Shrines.Count == 0)
            StructureManager.BuildStructure(FollowerLocation.Base, StructuresData.GetInfoByType(StructureBrain.TYPES.SHRINE, 0), Local.transform.position + new Vector3(0f, 5f), Vector2Int.one);
        yield return Within(15f, () => BuildingShrine.Shrines.Count > 0 && BuildingShrine.Shrines[0].StructureBrain != null, "No shrine here");
        yield return new WaitForSecondsRealtime(2f);
        BuildingShrine shrine = BuildingShrine.Shrines[0];
        int Shown() => (int)ViewsField("OrbsShown");
        foreach (bool hostActs in new[] { true, false })
        {
            string turn = hostActs ? "host" : "guest";
            bool acts = _host == hostActs;
            Local.transform.position = shrine.transform.position + new Vector3(acts ? -2f : 2f, -3f);
            CameraFollowTarget.Instance.SnapTo(Local.transform.position);
            yield return new WaitForSecondsRealtime(1f);
            int before = Shown();
            yield return Both("orbs-" + turn);
            if (acts)
                for (int i = 0; i < 6; i++)
                {
                    if (i % 2 == 0) SoulCustomTarget.Create(i == 0 ? Local.gameObject : Local.CameraBone, shrine.ReceiveSoulPosition.transform.position + Vector3.up * i, Color.white, null);
                    else SoulCustomTarget.Create(shrine.ReceiveSoulPosition, Local.transform.position + Vector3.right * (3f + i), Color.white, null, 0.2f);
                    yield return new WaitForSecondsRealtime(0.1f);
                }
            else
            {
                yield return new WaitForSecondsRealtime(0.45f);
                Shot("orbs-" + turn);
            }
            yield return new WaitForSecondsRealtime(1.5f);
            MP.Log.Info($"[trial] {turn} moved 6 orbs, acts={acts}, shown here {Shown() - before}");
            if (Shown() - before != (acts ? 0 : 6)) throw new Exception($"{turn} moved 6 orbs, here {Shown() - before} are shown");
            yield return Both("orbed-" + turn);
        }
        // The glow of the shrine itself.
        if (_host)
        {
            shrine.StructureBrain.SoulCount = shrine.StructureBrain.SoulMax / 2;
            shrine.UpdateBar();
        }
        yield return new WaitForSecondsRealtime(3f);
        string glow = $"{shrine.StructureBrain.SoulCount}/{shrine.StructureBrain.SoulMax}:{shrine.ShrineGlow.material.GetFloat("_Cutoff"):F2}:{shrine.ShrineCanLevelUp.activeSelf}";
        MP.Log.Info($"[trial] shrine: {glow}");
        yield return Both("glow", glow);
        if (ReadPartner("glow") != glow) throw new Exception($"The shrine is {glow} here and {ReadPartner("glow")} there");
    }

    private static Vector3 PlaceOf(int structure) => StructureBrain.TryFindBrainByID(in structure, out StructureBrain brain) ? brain.Data.Position : throw new Exception($"Nothing called {structure}");

    private IEnumerator WatchWork()
    {
        yield return Within(20f, () => MP.Runtime.Arrival.Over && !LetterBox.IsPlaying, "The Goat never arrived");
        // Building a shrine clears the ground, so that comes first.
        yield return Orbs();
        var trees = FindObjectsOfType<Interaction_Woodcutting>().Where(t => t.StructureBrain != null && !t.StructureBrain.Data.IsSapling && !((Structures_Tree)t.StructureBrain).TreeChopped &&
            Vector2.Distance(t.transform.position, BuildingShrine.Shrines[0].transform.position) > 12f).OrderBy(t => t.StructureInfo.ID).ToList();
        int[] treeIds = trees.Select(t => t.StructureInfo.ID).ToArray();
        Interaction_PlayerClearRubble[] rocks = FindObjectsOfType<Interaction_PlayerClearRubble>().Where(r => r.rubble?.structureBrain != null &&
            Vector2.Distance(r.transform.position, BuildingShrine.Shrines[0].transform.position) > 12f).OrderBy(r => r.rubble.StructureInfo.ID).ToArray();
        int[] rockIds = rocks.Select(r => r.rubble.StructureInfo.ID).ToArray();
        MP.Log.Info($"[trial] {trees.Count} trees and {rocks.Length} rocks");
        yield return Both("work", $"{treeIds[0]},{treeIds[1]},{string.Join(",", rockIds.Take(2))}");
        if (ReadPartner("work") != Read(FileName(_role, "work"))) throw new Exception("Different trees");

        // One stands at a tree, and the other goes far away.
        foreach (bool hostStays in new[] { true, false })
        {
            string turn = hostStays ? "host" : "guest";
            // A tree may have been felled by the turn before.
            yield return Both("tree" + turn);
            int treeId = treeIds.First(id => StructureBrain.TryFindBrainByID(in id, out StructureBrain alive) && !((Structures_Tree)alive).TreeChopped);
            Vector3 tree = PlaceOf(treeId) + new Vector3(0f, -1f);
            bool stays = _host == hostStays;
            foreach (bool near in new[] { true, false })
            {
                Local.transform.position = stays ? tree : tree + new Vector3(near ? 1.5f : 25f, near ? 0f : -8f);
                CameraFollowTarget.Instance.SnapTo(Local.transform.position);
                yield return Both($"stand{turn}{near}");
                yield return new WaitForSecondsRealtime(1f);
                // The badge appears over what somebody has worked on.
                if (stays && StructureBrain.TryFindBrainByID(in treeId, out StructureBrain standing)) ((Structures_Tree)standing).TreeHit(0.5f);
                yield return new WaitForSecondsRealtime(1.2f);
                yield return new WaitForEndOfFrame();
                Vector4 told = Shader.GetGlobalVector("_PlayerPosition");
                float off = Vector2.Distance(told, Local.transform.position);
                if (stays) Shot($"badge-{turn}-{(near ? "near" : "far")}");
                MP.Log.Info($"[trial] {turn} stays, together {near}: nearness is measured from {off:F1} away");
                if (off > 0.6f) throw new Exception($"Nearness is measured {off:F1} away from this player");
                yield return Both($"stood{turn}{near}");
            }
        }

        foreach (bool hostWorks in new[] { true, false })
            for (int kind = 0; kind < (rocks.Length > 1 ? 2 : 1); kind++)
            {
                string turn = (hostWorks ? "host" : "guest") + (kind == 0 ? "-tree" : "-rock");
                bool works = _host == hostWorks;
                // What is off the screen is switched off or made anew, so whoever works takes what stands nearest right then.
                Interaction Thing() => (kind == 0 ? FindObjectsOfType<Interaction_Woodcutting>().Where(t => t.StructureBrain != null && !t.StructureBrain.Data.IsSapling &&
                        !((Structures_Tree)t.StructureBrain).TreeChopped).Cast<Interaction>() : FindObjectsOfType<Interaction_PlayerClearRubble>().Where(r => r.rubble?.structureBrain != null))
                    .OrderBy(t => Vector2.Distance(t.transform.position, Local.transform.position)).FirstOrDefault();
                if (works)
                {
                    yield return Within(10f, () => Thing() != null, $"Nothing to work on for {turn}");
                    Vector3 at = Thing().transform.position;
                    Mark("place-" + turn, string.Format(CultureInfo.InvariantCulture, "{0},{1}", at.x, at.y));
                }
                string worker = hostWorks ? "Host" : "Client";
                yield return new WaitUntil(() => works || Partner("place-" + turn));
                float[] spot = Read(FileName(worker, "place-" + turn)).Split(',').Select(part => float.Parse(part, CultureInfo.InvariantCulture)).ToArray();
                Local.transform.position = new Vector3(spot[0], spot[1]) + new Vector3(works ? 0.8f : 2.5f, works ? 0f : -1.5f);
                CameraFollowTarget.Instance.SnapTo(Local.transform.position);
                yield return new WaitForSecondsRealtime(1f);
                yield return Both("ready-" + turn);
                _swings.Clear();
                _workPlayed.Clear();
                _watchWork = works ? Local : Remote;
                if (works) Thing().OnInteract(Local.state);
                yield return new WaitForSecondsRealtime(1.2f);
                if (!works) Shot("work-" + turn);
                yield return new WaitForSecondsRealtime(1.3f);
                if (works) Local.state.CURRENT_STATE = StateMachine.State.Idle;
                yield return new WaitForSecondsRealtime(1.2f);
                _watchWork = null;
                yield return Both("swings-" + turn, string.Join(",", _swings));
                if (!works)
                {
                    long[] real = ReadPartner("swings-" + turn).Split(',').Where(s => s.Length > 0).Select(s => long.Parse(s, CultureInfo.InvariantCulture)).ToArray();
                    string late = string.Join(" ", _swings.Select(at => real.Length == 0 ? "?" : real.OrderBy(r => Math.Abs(r - at)).Select(r => (at - r).ToString()).First()));
                    MP.Log.Info($"[trial] {turn}: {real.Length} swings there, {_swings.Count} here, off by ms: {late}; here: {string.Join(" ", _workPlayed)}");
                    if (real.Length < 2 || Math.Abs(real.Length - _swings.Count) > 1) throw new Exception($"{turn}: {real.Length} swings there, {_swings.Count} here: {string.Join(" ", _workPlayed)}");
                    if (_workPlayed[_workPlayed.Count - 1].StartsWith("actions/")) throw new Exception($"{turn}: still working here");
                }
                yield return Both("worked-" + turn);
            }
    }
}
