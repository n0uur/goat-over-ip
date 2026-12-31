using System;
using System.Collections.Generic;
using GoatOverIP.Core.Net;
using GoatOverIP.Core.Sync;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    // Work that both players and followers can do on one object: chopping, picking, mining, cleaning, building.
    //
    // The host counts every hit, so progress adds up and exactly one hit finishes the work. The client's hits are
    // sent instead of applied. When one of them finishes the work, the client runs the native completion with its
    // loot, and the host runs it without. LootSyncService shares whatever the finisher's machine drops.
    public sealed partial class StructureSyncService
    {
        private const float OwnSwingSeconds = 1.5f;

        private readonly SharedWork _work = new SharedWork();
        private readonly WorkPrediction<StructureBrain> _swings = new WorkPrediction<StructureBrain>();
        // Client: what to do once the host grants something that is more than a hit.
        private readonly Dictionary<int, Action> _prompts = new Dictionary<int, Action>();
        // Client: objects only this machine has. Their work is not shared.
        private readonly HashSet<StructureBrain> _alone = new HashSet<StructureBrain>();
        private readonly Dictionary<StructureBrain, float> _recentSwings = new Dictionary<StructureBrain, float>();
        private bool _serving;

        // ---------------- CLIENT ----------------

        /// <summary>Returns whether the native method may count the hit itself.</summary>
        internal bool OnHit(StructureBrain brain, float amount)
        {
            if (brain.Data.Destroyed && Connected) return false;
            if (!Guest || !Live || IsApplyingStructureFromNet || amount <= 0f || _alone.Contains(brain)) return true;

            var target = RefOf(brain);
            var action = StructureWorkAction.Hit;
            if (brain is Structures_BerryBush { IsCrop: true } crop && !target.Saved)
            {
                if (crop.CropID == -1) return true;
                action = StructureWorkAction.HitCrop;
                target.Id = crop.CropID;
            }
            Swing(brain, action, target, Mathf.Min(amount, StructureWork.MaxAmount));
            _recentSwings[brain] = Time.unscaledTime;
            // The callers of these two redraw the bar themselves.
            if (!(brain is Structures_Rubble) && !(brain is Structures_Waste)) ShowExpectedProgress(brain);
            return false;
        }

        private int Swing(StructureBrain brain, StructureWorkAction action, StructureRef target, float amount)
        {
            int sequence = _swings.Add(brain, amount);
            NetWriter w = StructurePacket.Begin(false, StructureMessage.Work);
            new StructureWork { Sequence = sequence, Action = action, Target = target, Amount = amount }.WriteTo(w);
            // Work on something this player just built must not overtake it.
            Flush();
            Send(w);
            return sequence;
        }

        // The record keeps the host's number. Only the bar and the tree's cracks look ahead.
        private void ShowExpectedProgress(StructureBrain brain)
        {
            StructuresData data = brain.Data;
            float progress = data.Progress;
            data.Progress = Mathf.Min(progress + _swings.Waiting(brain), RequiredFor(brain) * 0.99f);
            try { StructureViews.Guard(() => StructureViews.ShowProgress(brain)); }
            finally { data.Progress = progress; }
        }

        // The host's number after this player's own hit: the hit was already seen and heard here.
        private bool ShowOwnSwing(StructureBrain brain)
        {
            if (!_recentSwings.TryGetValue(brain, out float at)) return false;
            if (Time.unscaledTime - at > OwnSwingSeconds)
            {
                _recentSwings.Remove(brain);
                return false;
            }
            Structure view = StructureViews.Find(brain);
            if (view == null) return true;
            if (brain is Structures_Rubble)
            {
                Rubble rubble = view.GetComponentInChildren<Rubble>(true);
                if (rubble != null) rubble.UpdateBar(-1);
            }
            else if (brain is Structures_Waste)
            {
                Waste waste = view.GetComponentInChildren<Waste>(true);
                if (waste != null) waste.UpdateBar(-1);
            }
            return true;
        }

        private void OnWorkResult(StructureWorkResult result)
        {
            bool known = _swings.Take(result.Sequence, out StructureBrain brain);
            _prompts.TryGetValue(result.Sequence, out Action granted);
            _prompts.Remove(result.Sequence);
            if (!known || brain.Data.Destroyed) return;
            switch (result.Outcome)
            {
                case StructureWorkOutcome.Progress:
                    // Saved records get theirs from the cult state.
                    if (!IsSaved(brain.Data)) brain.Data.Progress = result.Progress;
                    break;
                case StructureWorkOutcome.Finished:
                    Repeat(granted ?? (() => Finish(brain)));
                    break;
                case StructureWorkOutcome.Unknown:
                    _alone.Add(brain);
                    break;
            }
        }

        // The native completion, on the machine whose player made the last hit.
        private void Finish(StructureBrain brain)
        {
            _recentSwings.Remove(brain);
            StructuresData data = brain.Data;
            switch (brain)
            {
                case Structures_Tree tree:
                    data.Progress = data.ProgressTarget;
                    tree.OnTreeComplete?.Invoke(true);
                    if (!data.Destroyed) brain.Remove();
                    break;
                case Structures_BerryBush bush:
                    // Harvesting also empties the plot, which the host has already done.
                    using (_runtime.CultState.Quiet())
                    {
                        data.Progress = data.ProgressTarget;
                        bush.OnTreeComplete?.Invoke(true);
                        if (!data.Destroyed && !data.CanRegrow) brain.Remove();
                    }
                    break;
                case Structures_Rubble rubble:
                    data.Progress = rubble.RemovalDurationInGameMinutes;
                    brain.Remove();
                    rubble.OnRemovalComplete?.Invoke();
                    break;
                case Structures_Waste waste:
                    using (_runtime.CultState.Quiet())
                    {
                        data.Progress = waste.RemovalDurationInGameMinutes;
                        waste.OnRemovalBegin?.Invoke();
                        brain.Remove();
                        waste.OnRemovalComplete?.Invoke();
                    }
                    break;
                // Build sites turn into the finished building on the host, and that arrives as a record.
            }
        }

        // Host's progress on something without a saved record.
        private void OnPartnerProgress(StructureProgress progress)
        {
            StructureBrain brain = progress.Crop ? CropOn(progress.Target.Id) : Resolve(progress.Target);
            if (brain == null || brain.Data.Destroyed) return;
            brain.Data.Progress = progress.Progress;
            Repeat(() => StructureViews.ShowProgress(brain));
        }

        /// <summary>Taking down a build site returns its materials, unless a follower just finished it.</summary>
        internal bool OnCancelBuildSite(Interaction_PlayerBuild site, StateMachine state)
        {
            if (!Guest || !Live || IsApplyingStructureFromNet) return true;
            StructureBrain brain = site.buildSitePlot.StructureBrain;
            Ask(brain, StructureWorkAction.CancelBuildSite, () => { if (site != null) site.OnSecondaryInteract(state); });
            return false;
        }

        /// <summary>In the shrine room the last hit marks the record and does not remove it.</summary>
        internal bool OnMineShrineRubble(Interaction_PlayerClearRubble miner, string animationEvent)
        {
            if (!Guest || !Live || IsApplyingStructureFromNet || animationEvent != "Chop" || PlayerFarming.Location != FollowerLocation.DLC_ShrineRoom) return true;
            Structures_Rubble brain = miner.rubble.structureBrain;
            float expected = brain.Data.Progress + _swings.Waiting(brain) + 6f + UpgradeSystem.Mining;
            if (brain.Data.Destroyed || expected < brain.RemovalDurationInGameMinutes) return true;
            Ask(brain, StructureWorkAction.BreakShrineRubble, () =>
            {
                if (miner == null) return;
                // The native method compares the record with the last hit.
                float progress = brain.Data.Progress;
                brain.Data.Progress = brain.RemovalDurationInGameMinutes - 1f;
                try { StructureViews.Call(miner, "SimpleSpineAnimator_OnSpineEvent", animationEvent); }
                finally { brain.Data.Progress = progress; }
            });
            return false;
        }

        private void Ask(StructureBrain brain, StructureWorkAction action, Action granted) =>
            _prompts[Swing(brain, action, RefOf(brain), 0f)] = granted;

        // ---------------- HOST ----------------

        private void HostWork(int peerId, StructureWork work)
        {
            var result = new StructureWorkResult { Sequence = work.Sequence, Outcome = StructureWorkOutcome.Gone };
            // What the completion removes is sent with the next flush, so the finisher hears of the finish first.
            _serving = true;
            try
            {
                Guard(() =>
                {
                    if (work.Action == StructureWorkAction.HitCrop) HitCrop(work, ref result);
                    else ServeWork(work, ref result);
                });
            }
            finally { _serving = false; }
            NetWriter w = StructurePacket.Begin(true, StructureMessage.WorkResult);
            result.WriteTo(w);
            _sendToPeer(peerId, w.ToArray(), DeliveryMode.ReliableOrdered);
        }

        private void ServeWork(in StructureWork work, ref StructureWorkResult result)
        {
            StructureBrain brain = Resolve(work.Target);
            if (brain == null)
            {
                result.Outcome = work.Target.Saved ? StructureWorkOutcome.Gone : StructureWorkOutcome.Unknown;
                return;
            }
            if (brain.Data.Destroyed) return;
            switch (work.Action)
            {
                case StructureWorkAction.CancelBuildSite:
                    if (!(brain is Structures_BuildSite)) return;
                    result.Outcome = StructureWorkOutcome.Finished;
                    RemoveLocal(brain, StructureRemovalFlags.None);
                    return;
                case StructureWorkAction.BreakShrineRubble:
                    if (!(brain is Structures_Rubble)) return;
                    result.Outcome = StructureWorkOutcome.Finished;
                    brain.Data.Destroyed = true;
                    HideBroken(brain);
                    return;
            }

            float required = RequiredFor(brain), progress = brain.Data.Progress;
            if (required <= 0f)
            {
                result.Outcome = StructureWorkOutcome.Unknown;
                return;
            }
            if (brain is Structures_Tree && brain.Data.IsSapling) return;
            result.Outcome = SharedWork.Hit(ref progress, work.Amount, required);
            result.Progress = progress;
            bool finished = result.Outcome == StructureWorkOutcome.Finished;
            if (result.Outcome != StructureWorkOutcome.Gone) ApplyHit(brain, work.Amount, finished);
            if (finished && brain.Data.Destroyed) StructureViews.DropUnseen(brain.Data);
        }

        private static float RequiredFor(StructureBrain brain)
        {
            switch (brain)
            {
                case Structures_Tree _:
                case Structures_BerryBush _: return brain.Data.ProgressTarget;
                case Structures_Rubble rubble: return rubble.RemovalDurationInGameMinutes;
                case Structures_Waste waste: return waste.RemovalDurationInGameMinutes;
                // Some buildings are finished by the first tick.
                case Structures_BuildSite _:
                case Structures_BuildSiteProject _: return Mathf.Max(1, StructuresData.BuildDurationGameMinutes(brain.Data.ToBuildType));
                default: return 0f;
            }
        }

        private void ApplyHit(StructureBrain brain, float amount, bool finishing)
        {
            switch (brain)
            {
                case Structures_Tree tree:
                    tree.TreeHit(amount, false);
                    if (finishing && !brain.Data.Destroyed) brain.Remove();
                    break;
                case Structures_BerryBush bush:
                    bush.PickBerries(amount, false);
                    if (finishing && !brain.Data.Destroyed && !brain.Data.CanRegrow) brain.Remove();
                    break;
                case Structures_Rubble rubble:
                    if (finishing) BreakWithoutLoot(brain);
                    rubble.RemovalProgress += amount;
                    if (!finishing) rubble.UpdateProgress();
                    break;
                case Structures_Waste waste:
                    if (finishing) BreakWithoutLoot(brain);
                    waste.RemovalProgress += amount;
                    if (!finishing) waste.UpdateProgress();
                    break;
                case Structures_BuildSite site:
                    site.BuildProgress += amount;
                    break;
                case Structures_BuildSiteProject project:
                    project.BuildProgress += amount;
                    break;
            }
        }

        // Rubble drops its loot when the object is destroyed, unless this is set, and then it stays silent as well.
        private static void BreakWithoutLoot(StructureBrain brain)
        {
            brain.ForceRemoved = true;
            if (brain.Data.Location != PlayerFarming.Location || BiomeConstants.Instance == null) return;
            AudioManager.Instance.PlayOneShot(SoundConstants.GetBreakSoundPathForMaterial(SoundConstants.SoundMaterial.Stone), brain.Data.Position);
            BiomeConstants.Instance.EmitSmokeExplosionVFX(brain.Data.Position);
        }

        private void HideBroken(StructureBrain brain)
        {
            Structure view = StructureViews.Find(brain);
            if (view == null) return;
            BreakWithoutLoot(brain);
            // Destroying it also lets go of players who are still mining.
            UnityEngine.Object.Destroy(view.gameObject);
        }

        private void HitCrop(in StructureWork work, ref StructureWorkResult result)
        {
            int plotId = work.Target.Id;
            var plot = StructureManager.GetStructureByID<Structures_FarmerPlot>(plotId);
            if (plot == null) return;
            Structures_BerryBush crop = CropOn(plotId);
            if (crop != null && !crop.Data.Destroyed)
            {
                float progress = crop.Data.Progress;
                result.Outcome = SharedWork.Hit(ref progress, work.Amount, crop.Data.ProgressTarget);
                result.Progress = progress;
                if (result.Outcome == StructureWorkOutcome.Gone) return;
                // Its devotion goes to the player who picks it.
                if (result.Outcome == StructureWorkOutcome.Finished) plot.Data.SoulCount = 0;
                crop.PickBerries(work.Amount, false);
                return;
            }
            bool standing = plot.HasPlantedSeed() && (plot.CanPickCrop() || plot.Data.Withered);
            StructuresData type = StructuresData.GetInfoByType((StructureBrain.TYPES)work.Target.Type, 0);
            result.Outcome = _work.HitUnseen(plotId, standing, work.Amount, type?.ProgressTarget ?? Interaction_Berries.BERRY_MAX_HP, out result.Progress);
            if (result.Outcome != StructureWorkOutcome.Finished) return;
            plot.Data.SoulCount = 0;
            plot.Harvest();
        }

        private static Structures_BerryBush CropOn(int plotId)
        {
            foreach (FarmPlot plot in FarmPlot.FarmPlots)
            {
                if (plot == null || plot.StructureInfo?.ID != plotId || plot._activeCropController == null) continue;
                Interaction_Berries bush = plot._activeCropController.GetComponentInChildren<Interaction_Berries>();
                return bush != null ? bush.StructureBrain : null;
            }
            return null;
        }

        /// <summary>Host: after any native hit by the host or a follower. Saved records report through the cult state.</summary>
        internal void OnWorked(StructureBrain brain)
        {
            if (!Host || !Live || _serving || IsApplyingStructureFromNet || brain.Data.Destroyed || IsSaved(brain.Data)) return;
            var progress = new StructureProgress { Target = RefOf(brain), Progress = brain.Data.Progress };
            if (brain is Structures_BerryBush { IsCrop: true } crop)
            {
                if (crop.CropID == -1) return;
                progress.Crop = true;
                progress.Target.Id = crop.CropID;
            }
            NetWriter w = StructurePacket.Begin(true, StructureMessage.Progress);
            progress.WriteTo(w);
            Send(w);
        }

        /// <summary>Host: the host's own player broke a rock in the shrine room.</summary>
        internal void OnShrineRubbleBroken(Rubble rubble)
        {
            StructureBrain brain = rubble != null ? rubble.structureBrain : null;
            if (!Host || !Live || IsApplyingStructureFromNet || brain == null || !brain.Data.Destroyed || !IsSaved(brain.Data)) return;
            if (_changes.Exists(c => ReferenceEquals(c.Data, brain.Data))) return;
            _changes.Add(new Change
            {
                Kind = ChangeKind.Remove,
                Data = brain.Data,
                Removal = new StructureRemoval { Target = RefOf(brain), Flags = StructureRemovalFlags.KeepRecord }
            });
        }
    }
}
