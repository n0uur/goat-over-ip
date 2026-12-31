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
        private float _nextResolve, _usedAt;
        // The action that waits for the host's answer.
        private int _pending;
        // Some menus take a moment to load after the press.
        private const float DoneAfter = 1.5f;
        private static readonly System.Reflection.MethodInfo InteractMethod = HarmonyLib.AccessTools.Method(typeof(Interactor), "Interact");
        private static readonly System.Reflection.MethodInfo ReadyMethod = HarmonyLib.AccessTools.Method(typeof(Interactor), "IsInStateToInteract");
        private bool Host => _runtime.Session.IsHost;
        private bool Connected => _runtime.Session.Phase == ConnectionPhase.InGame && _runtime.Session.HasRemotePlayers;
        public InteractionFocus LocalFocus => _focus.CanUse ? _focus.Local : default;
        public InteractionFocus RemoteFocus => _focus.Remote;

        public InteractionSyncService(MultiplayerRuntime runtime, Action<byte[], DeliveryMode> send)
        {
            _runtime = runtime;
            _send = send;
        }

        // Everybody has a fishing line of their own.
        private static bool Shared(Interaction item) => item is Interaction_Fishing || item.allowMultipleInteractors &&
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

        // ---------------- WHO MAY USE IT ----------------

        // Vanilla gives a prompt to whoever stands there first and hides it from the other. That is fine on a sofa, but online the other
        // sees a thing that does nothing. So both get the prompt, and it belongs to a player from the press until they are done.

        /// <summary>The partner's name while they use what this player stands at.</summary>
        public string UsedByPartner
        {
            get
            {
                PlayerFarming local = _runtime.RemotePlayers.LocalPlayer;
                if (!Connected || local == null || _mirrored == null || !_mirrored.isActiveAndEnabled || _runtime.NativeSequencePlaying ||
                    Vector3.Distance(_mirrored.transform.position + _mirrored.ActivatorOffset, local.transform.position) > _mirrored.ActivateDistance) return null;
                return _runtime.Session.GetPrimaryRemote()?.Name ?? (Host ? "Goat" : "Lamb");
            }
        }

        /// <summary>Before a prompt's action (1 to 4) runs. False when the partner has it, or when the host still has to agree;
        /// then it runs as soon as the answer is there.</summary>
        internal bool CanDispatch(Interactor actor, Interaction item, int action)
        {
            if (!Connected || _runtime.RemotePlayers.LocalPlayer?.interactor != actor) return true;
            if (item == null) return false;
            return Shared(item) || Claim(item, action);
        }

        private bool Claim(Interaction item, int action)
        {
            if (_candidate == item && !_focus.Local.Empty && InScope(_focus.Local))
            {
                if (!_focus.CanUse)
                {
                    if (action > 0) _pending = action;
                    return false;
                }
                _usedAt = Time.unscaledTime;
                return true;
            }
            ClearSelection();
            bool changed = _focus.Select(Host, Identify(item));
            if (_focus.Local.Empty)
            {
                if (changed) Resync();
                return false;
            }
            _candidate = item;
            _usedAt = Time.unscaledTime;
            _pending = _focus.CanUse ? 0 : action;
            Resync();
            return _focus.CanUse;
        }

        // The host agreed: the press from a moment ago counts now.
        private void RunPending()
        {
            int action = _pending;
            _pending = 0;
            Interactor actor = _runtime.RemotePlayers.LocalPlayer?.interactor;
            if (action == 0 || actor == null || _candidate == null || !_candidate.isActiveAndEnabled) return;
            if (action == 1)
            {
                InteractMethod.Invoke(actor, new object[] { _candidate });
                return;
            }
            if (!(bool)ReadyMethod.Invoke(actor, null)) return;
            StateMachine state = _runtime.RemotePlayers.LocalPlayer.state;
            if (action == 2) _candidate.OnSecondaryInteract(state);
            else if (action == 3) _candidate.OnThirdInteract(state);
            else _candidate.OnFourthInteract(state);
        }

        private void ClearSelection()
        {
            _candidate = null;
            _pending = 0;
            if (_focus.Local.Empty) return;
            // What it changed must be there before the partner may use the same thing.
            if (Connected) _runtime.CultState.Flush();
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
            else if (_focus.CanUse && _pending != 0) RunPending();
            Mirror();
        }

        public void Resync() => _send(_focus.Snapshot(), DeliveryMode.ReliableOrdered);

        public void Tick()
        {
            var local = _runtime.RemotePlayers.LocalPlayer;
            Interaction near = local != null && local.interactor != null ? local.interactor.CurrentInteraction : null;
            // Holding a button down claims it from the start.
            if (near != null && near.HoldToInteract && near.HoldBegun && near.HoldProgress > 0f && !Shared(near) && _candidate != near && _focus.Local.Empty) Claim(near, 0);
            if (!_focus.Local.Empty)
            {
                if (_candidate == null || !_candidate.isActiveAndEnabled || !InScope(_focus.Local) || MMTransition.IsPlaying)
                    ClearSelection();
                else if (local != null)
                {
                    bool holding = _candidate.FreezeCoopPlayersOnHoldToInteract && _candidate.HoldBegun && _focus.CanUse;
                    if (holding != _focus.Holding && _focus.Select(Host, _focus.Local, holding)) Resync();
                    bool busy = _candidate.HoldBegun || local.GoToAndStopping || _runtime.NativeSequencePlaying || UIMenuBase.ActiveMenus.Count > 0 ||
                        (local.state.CURRENT_STATE != StateMachine.State.Idle && local.state.CURRENT_STATE != StateMachine.State.Moving);
                    if (busy && _focus.CanUse) _usedAt = Time.unscaledTime;
                    // Done, or the host never answered.
                    else if (Time.unscaledTime - _usedAt > DoneAfter) ClearSelection();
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
            _pending = 0;
            _nextResolve = 0;
        }
    }
}
