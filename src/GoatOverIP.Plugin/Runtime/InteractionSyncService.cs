using System;
using GoatOverIP.Core.Net;
using GoatOverIP.Core.Session;
using GoatOverIP.Core.Sync;
using Lamb.UI;
using MMBiomeGeneration;
using MMTools;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    public sealed class InteractionSyncService
    {
        private readonly MultiplayerRuntime _runtime;
        private readonly Action<byte[], DeliveryMode> _send;
        private readonly InteractionFocusSync _focus = new InteractionFocusSync();
        private Interaction _candidate, _mirrored;
        private PlayerFarming _frozenByHold;
        private float _nextResolve;
        private bool Host => _runtime.Session.IsHost;
        private bool Connected => _runtime.Session.Phase == ConnectionPhase.InGame && _runtime.Session.HasRemotePlayers;
        public InteractionFocus LocalFocus => _focus.CanUse ? _focus.Local : default;
        public InteractionFocus RemoteFocus => _focus.Remote;

        public InteractionSyncService(MultiplayerRuntime runtime, Action<byte[], DeliveryMode> send)
        {
            _runtime = runtime;
            _send = send;
        }

        private static bool Shared(Interaction item) => item.allowMultipleInteractors &&
            (Interactor.UseRegions || item.CanMultiplePlayersInteract || Interactor.CanBothPlayersInteraction(item));

        private static bool InScope(InteractionFocus target)
        {
            if (target.Empty || target.Location != (int)PlayerFarming.Location) return false;
            var biome = BiomeGenerator.Instance;
            return biome == null ? target.Seed == 0 && target.RoomX == 0 && target.RoomY == 0 :
                target.Seed == biome.Seed && target.RoomX == biome.CurrentX && target.RoomY == biome.CurrentY;
        }

        private static InteractionFocus Identify(Interaction item)
        {
            int location = (int)PlayerFarming.Location;
            var biome = BiomeGenerator.Instance;
            int seed = biome == null ? 0 : biome.Seed;
            int x = biome == null ? 0 : biome.CurrentX;
            int y = biome == null ? 0 : biome.CurrentY;
            string component = item.GetType().FullName;
            var follower = item.GetComponentInParent<Follower>();
            if (follower != null && follower.Brain?.Info != null)
                return new InteractionFocus(location, seed, x, y, component, FocusKind.Follower, follower.Brain.Info.ID);
            var structure = item.GetComponentInParent<Structure>();
            if (structure != null && structure.Structure_Info != null)
                return new InteractionFocus(location, seed, x, y, component, FocusKind.Structure, structure.Structure_Info.ID);
            Vector3 pos = item.transform.position + item.ActivatorOffset;
            return new InteractionFocus(location, seed, x, y, component, FocusKind.World, 0,
                Mathf.RoundToInt(pos.x * 10), Mathf.RoundToInt(pos.y * 10));
        }

        // Runs between vanilla's target search and its prompt, hold and four dispatch branches.
        // A pending target is not offered to the player until the host has seen that selection.
        public void OnSelection(Interactor actor)
        {
            if (!Connected || _runtime.RemotePlayers.LocalPlayer?.interactor != actor) return;
            Interaction item = actor.CurrentInteraction;
            // Vanilla filters character-only prompts immediately after its search. Do not
            // reserve Goat's twin podium just because Lamb is still standing beside it.
            if (item == null || (item.GoatOnly && Host) || (item.LambOnly && !Host) || Shared(item))
            {
                ClearSelection();
                return;
            }
            if (_candidate != item || !InScope(_focus.Local))
            {
                _candidate = item;
                if (_focus.Select(Host, Identify(item))) Resync();
            }
            if (!_focus.CanUse) actor.CurrentInteraction = null;
        }

        public bool CanDispatch(Interactor actor, Interaction item)
        {
            if (!Connected || _runtime.RemotePlayers.LocalPlayer?.interactor != actor) return true;
            return item != null && (Shared(item) || (_focus.CanUse && item == _candidate && InScope(_focus.Local)));
        }

        private void ClearSelection()
        {
            _candidate = null;
            if (_focus.Select(Host, default) && Connected) Resync();
        }

        public void Handle(NetReader reader)
        {
            var previous = _focus.Remote;
            _focus.Receive(Host, reader);
            if (!previous.Equals(_focus.Remote))
            {
                ClearMirror();
                _nextResolve = 0;
            }
            if (Host) Resync();
            else if (!_focus.Local.Empty && _focus.Local.Equals(_focus.Remote)) ClearSelection();
            Mirror();
        }

        public void Resync() => _send(_focus.Snapshot(), DeliveryMode.ReliableOrdered);

        public void Tick()
        {
            var local = _runtime.RemotePlayers.LocalPlayer;
            if (!_focus.Local.Empty)
            {
                if (_candidate == null || !_candidate.isActiveAndEnabled || !InScope(_focus.Local) || MMTransition.IsPlaying)
                    ClearSelection();
                else if (local != null)
                {
                    bool holding = _candidate.FreezeCoopPlayersOnHoldToInteract && _candidate.HoldBegun && _focus.CanUse;
                    if (holding != _focus.Holding && _focus.Select(Host, _focus.Local, holding)) Resync();
                    // Interactor clears the prompt while a menu owns input. Keep the focus until native control resumes.
                    if (_focus.CanUse && local.interactor != null && local.interactor.CurrentInteraction == null &&
                        !local.GoToAndStopping && !_runtime.NativeSequencePlaying && UIMenuBase.ActiveMenus.Count == 0 &&
                        (local.state.CURRENT_STATE == StateMachine.State.Idle || local.state.CURRENT_STATE == StateMachine.State.Moving) &&
                        local.interactor.PreviousInteraction == _candidate) ClearSelection();
                }
            }
            Mirror();
        }

        private void Mirror()
        {
            var remote = _runtime.RemotePlayers.RemotePlayer;
            if (remote == null || remote.interactor == null || MMTransition.IsPlaying || !InScope(_focus.Remote))
            {
                ClearMirror();
                return;
            }
            if (_mirrored == null && Time.unscaledTime >= _nextResolve)
            {
                _nextResolve = Time.unscaledTime + 0.25f;
                foreach (Interaction item in Interaction.interactions)
                {
                    if (item != null && item.GetType().FullName == _focus.Remote.Component && Identify(item).Equals(_focus.Remote))
                    {
                        _mirrored = item;
                        break;
                    }
                }
            }
            // Vanilla GetClosestInteraction checks this exact field on the other player.
            remote.interactor.CurrentInteraction = _mirrored;
            if (!_focus.RemoteHolding || _mirrored == null || !_mirrored.FreezeCoopPlayersOnHoldToInteract)
            {
                ReleaseHold();
                return;
            }
            var local = _runtime.RemotePlayers.LocalPlayer;
            if (_frozenByHold == null && local != null && !_runtime.NativeSequencePlaying &&
                (local.state.CURRENT_STATE == StateMachine.State.Idle || local.state.CURRENT_STATE == StateMachine.State.Moving))
            {
                PlayerFarming.SetStateForAllPlayers(StateMachine.State.InActive, false, remote);
                _frozenByHold = local;
            }
        }

        private void ReleaseHold()
        {
            if (_frozenByHold != null && _frozenByHold.state != null &&
                _frozenByHold.state.CURRENT_STATE == StateMachine.State.InActive && !_runtime.NativeSequencePlaying &&
                !MMTransition.IsPlaying && UIMenuBase.ActiveMenus.Count == 0)
                _frozenByHold.state.CURRENT_STATE = StateMachine.State.Idle;
            _frozenByHold = null;
        }

        private void ClearMirror()
        {
            var remote = _runtime.RemotePlayers.RemotePlayer;
            if (remote != null && remote.interactor != null && remote.interactor.CurrentInteraction == _mirrored)
                remote.interactor.CurrentInteraction = null;
            _mirrored = null;
            ReleaseHold();
        }

        public void LeaveScene()
        {
            ClearSelection();
            ClearMirror();
        }

        public void Reset()
        {
            ClearMirror();
            _focus.Reset();
            _candidate = null;
            _nextResolve = 0;
        }
    }
}
