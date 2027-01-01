using System;
using System.Collections;
using System.Collections.Generic;
using GoatOverIP.Core.Net;
using HarmonyLib;
using MMTools;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    // The Lamb summons the Goat, as in local co-op, once each time the guest joins. Native (CoopManager.CoopSpawnEffects) takes the
    // stage for it, which would be mirrored to the partner a second time, and hands out the co-op cards. This only shows it: every
    // machine moves its own player, whose animation the partner sees anyway, and adds sound and light.
    public sealed class GoatArrival
    {
        private enum Message : byte { Ready, Play, Skip, Drop }

        private const float SettledFor = 1f, SettledInRun = 0.25f, GuestPatience = 12f, LoadingPatience = 60f;
        // Long enough to answer how hard a new cult should be, which is what the host is asked just as the first guest arrives.
        private const float HostPatience = 30f, AnswerPatience = 35f, TellAfter = 2f, Beside = 1.5f, Near = 3f, LongestShow = 7f;

        private readonly MultiplayerRuntime _runtime;
        private readonly Action<byte[], DeliveryMode> _send;
        private readonly FileLogger _log;
        private readonly List<Renderer> _hidden = new List<Renderer>();
        private static readonly AccessTools.FieldRef<PlayerFarming, bool> MarkerVisible = AccessTools.FieldRefAccess<PlayerFarming, bool>("isCoopIndicatorVisible");
        private PlayerFarming _hiddenGoat;
        private bool _markerWasVisible;
        private bool _expected, _ready, _told, _held, _shielded;
        private float _since, _freeSince;
        private Coroutine _show;

        /// <summary>How often it was shown to the end on this machine.</summary>
        public int Shown { get; private set; }
        /// <summary>The Goat is here, with or without a show.</summary>
        public bool Over => !_expected && _show == null;
        /// <summary>The Lamb is summoning right now.</summary>
        internal bool Plays => _show != null;
        /// <summary>The guest waits unseen, and can do nothing meanwhile.</summary>
        internal bool Holds => _held;

        public GoatArrival(MultiplayerRuntime runtime, Action<byte[], DeliveryMode> send, FileLogger log)
        {
            _runtime = runtime;
            _send = send;
            _log = log;
        }

        private bool Host => _runtime.Session.IsHost;
        private PlayerFarming Local => _runtime.RemotePlayers.LocalPlayer;
        private PlayerFarming Goat => Host ? _runtime.RemotePlayers.RemotePlayer : _runtime.RemotePlayers.LocalPlayer;
        private PlayerFarming Lamb => Host ? _runtime.RemotePlayers.LocalPlayer : _runtime.RemotePlayers.RemotePlayer;

        /// <summary>A guest was let in (host), or this guest is about to load the host's world.</summary>
        public void Expect()
        {
            Reset();
            _expected = true;
            _since = Time.unscaledTime;
            _freeSince = float.PositiveInfinity;
        }

        public void Reset()
        {
            if (_show != null) _runtime.StopCoroutine(_show);
            _show = null;
            _expected = _ready = _told = false;
            Reveal();
            Release();
        }

        public void Handle(NetReader r)
        {
            var message = (Message)r.ReadByte();
            if (!_expected)
            {
                // Called off here already, and the guest is still waiting unseen.
                if (message == Message.Ready && Host && _show == null) Send(Message.Skip);
                return;
            }
            if (message == Message.Ready && Host)
            {
                _ready = true;
                _since = Time.unscaledTime;
            }
            else if ((message == Message.Play || message == Message.Drop) && !Host) Begin(message == Message.Drop);
            else if (message == Message.Skip && !Host) End("the host is busy");
        }

        /// <summary>Somebody goes elsewhere before it could start.</summary>
        public void LeaveScene()
        {
            if (!_expected) return;
            if (!Host && !_ready) Send(Message.Ready);
            End("another place is loading");
        }

        public void Tick()
        {
            if (!_expected) return;
            Hide();
            if (!Host) Hold();
            float now = Time.unscaledTime;
            // One scene can follow another a moment later, as in a new cult. Only a calm second counts.
            if (Local == null || !IsQuiet()) _freeSince = float.PositiveInfinity;
            else if (float.IsPositiveInfinity(_freeSince)) _freeSince = now;
            bool settled = now - _freeSince > (EncounterSyncService.InDungeon ? SettledInRun : SettledFor);
            if (Host)
            {
                if (!_ready)
                {
                    // Still loading. Nobody stays invisible because a message never came.
                    if (now - _since > LoadingPatience) End("the guest never got ready");
                }
                else if (Goat != null && Goat.gameObject.activeInHierarchy && (settled || IsFighting() && IsUndisturbed()))
                {
                    // Nobody has time for a scene in a fight, and it may last. Then the Goat comes down by itself while the Lamb fights on.
                    bool drop = !settled;
                    Send(drop ? Message.Drop : Message.Play);
                    Begin(drop);
                }
                else if (now - _since > HostPatience)
                {
                    Send(Message.Skip);
                    End("the host is busy");
                }
                return;
            }

            if (_ready)
            {
                if (now - _since > AnswerPatience) End("no answer from the host");
                else if (!_told && now - _since > TellAfter)
                {
                    _told = true;
                    _runtime.ShowToast($"{_runtime.Session.GetPrimaryRemote()?.Name ?? "Your partner"} will summon you in a moment.");
                }
                return;
            }
            if (Local == null || MMTransition.IsPlaying) _since = now;
            if (settled)
            {
                _ready = true;
                _since = now;
                Send(Message.Ready);
            }
            else if (now - _since > GuestPatience)
            {
                Send(Message.Ready);
                End("a scene is playing");
            }
        }

        private void Send(Message message)
        {
            var w = new NetWriter(PacketType.GoatArrival, 4);
            w.WriteByte((byte)message);
            _send(w.ToArray(), DeliveryMode.ReliableOrdered);
        }

        private bool IsUndisturbed() => !_runtime.NativeSequencePlaying && !MMTransition.IsPlaying && global::Lamb.UI.UIMenuBase.ActiveMenus.Count == 0 &&
            (Host || !EncounterSyncService.InDungeon || _runtime.DoorSync.IsSettled);

        private bool IsQuiet() => IsUndisturbed() && (Host ? _runtime.FollowerSync.PlayerFree() && !IsFighting() : _held || _runtime.FollowerSync.PlayerFree());

        private void Hold()
        {
            PlayerFarming own = Local;
            if (own == null || own.state == null || MMTransition.IsPlaying) return;
            if (!own.health.untouchable) own.health.untouchable = _shielded = true;
            // Scenes and menus have a hold of their own.
            if (own.state.CURRENT_STATE != StateMachine.State.Idle && own.state.CURRENT_STATE != StateMachine.State.Moving) return;
            own.state.CURRENT_STATE = StateMachine.State.InActive;
            own.playerController.speed = 0f;
            own.unitObject.vx = own.unitObject.vy = 0f;
            _held = true;
        }

        private void Release()
        {
            PlayerFarming own = Local;
            if (own != null && own.state != null)
            {
                if (_held && own.state.CURRENT_STATE == StateMachine.State.InActive && !_runtime.NativeSequencePlaying) own.state.CURRENT_STATE = StateMachine.State.Idle;
                if (_shielded) own.health.untouchable = false;
            }
            _held = _shielded = false;
        }

        private static bool IsFighting() => Health.team2.Exists(h => h != null && h.HP > 0f && h.gameObject.activeInHierarchy && h.GetComponent<UnitObject>() != null);

        // Only the picture: the object has to stay active for everything else that follows both players. The game switches parts of it on
        // and off meanwhile, so what it chose stays untouched.
        private void Hide()
        {
            PlayerFarming goat = Goat;
            if (goat == null) return;
            if (_hiddenGoat != goat)
            {
                Reveal();
                _hiddenGoat = goat;
                _markerWasVisible = MarkerVisible(goat);
            }
            // The numbered triangle overhead is no Renderer. The game shows it every frame that this allows.
            goat.SetCoopIndicatorVisibility(false);
            if (goat.CoopIndicatorGoat != null) goat.CoopIndicatorGoat.SetActive(false);
            foreach (Renderer part in goat.GetComponentsInChildren<Renderer>(false))
            {
                if (part.forceRenderingOff) continue;
                part.forceRenderingOff = true;
                _hidden.Add(part);
            }
        }

        private void Reveal()
        {
            foreach (Renderer part in _hidden) if (part != null) part.forceRenderingOff = false;
            _hidden.Clear();
            if (_hiddenGoat != null) _hiddenGoat.SetCoopIndicatorVisibility(_markerWasVisible);
            _hiddenGoat = null;
        }

        private void End(string why)
        {
            _expected = false;
            Reveal();
            Release();
            _log.Info($"[ARRIVAL] The Goat simply appears: {why}.");
        }

        private void Begin(bool drop)
        {
            _expected = false;
            _show = _runtime.StartCoroutine(Show(drop));
        }

        // Dropping in leaves out what the Lamb does.
        private IEnumerator Show(bool drop)
        {
            PlayerFarming lamb = Lamb, goat = Goat, own = Local;
            bool finished = false, acts = !drop || !Host;
            if (lamb != null && goat != null && own != null)
            {
                _log.Info(drop ? "[ARRIVAL] The Goat drops into the fight." : "[ARRIVAL] The Lamb summons the Goat.");
                if (acts) own.state.CURRENT_STATE = StateMachine.State.CustomAnimation;
                // Whoever walked off unseen while the host was busy still lands beside the Lamb.
                if (!Host && Vector2.Distance(goat.transform.position, lamb.transform.position) > Near)
                    goat.transform.position = lamb.transform.position + new Vector3(Beside, 0f, 0f);
                if (!drop) GameManager.GetInstance().CameraSetTargetZoom(6f);
                Play("event:/Stings/goat_spawn");
                if (Host && !drop)
                {
                    lamb.StopRidingOnAnimal();
                    lamb.state.facingAngle = Utils.GetAngle(lamb.transform.position, goat.transform.position);
                    lamb.CustomAnimation("spawn-goat", Loop: false);
                }
                float start = Time.time - (drop ? 1.37f : 0f);
                int step = drop ? 1 : 0;
                while (own != null && lamb != null && goat != null && !Interrupted(own, drop, acts))
                {
                    float at = Time.time - start;
                    if (step < 3) Hide();
                    if (!Host && own.state.CURRENT_STATE != StateMachine.State.CustomAnimation)
                    {
                        // The room has just been entered, and native hands the controls back to everybody.
                        own.state.CURRENT_STATE = StateMachine.State.CustomAnimation;
                        if (step >= 3) goat.CustomAnimation("respawn-fast-goat", Loop: false);
                    }
                    if (step == 0 && at >= 0.5f)
                    {
                        step++;
                        Play("event:/player/standard_jump_spin_float");
                    }
                    else if (step == 1 && at >= 1.37f)
                    {
                        step++;
                        AudioManager.Instance.PlayOneShot("event:/relics/demon_spawn", lamb.transform.position);
                        for (int i = 0; i < 5; i++)
                            SoulCustomTarget.Create(goat.gameObject, lamb.transform.position + new Vector3(-0.033f, 0.33f, -1.2f), Color.black, null, 0.2f, 20f,
                                AddZOffset: false, UseDeltaTime: true, fromPool: false, "", "");
                    }
                    else if (step == 2 && at >= 1.87f)
                    {
                        step++;
                        if (!Host) goat.CustomAnimation("respawn-fast-goat", Loop: false);
                        AudioManager.Instance.PlayOneShot("event:/relics/lightning/lightning_impact", goat.transform.position);
                        AudioManager.Instance.PlayOneShotWithInstanceCleanup("event:/player/goat_player/goat_bell", null).setVolume(CoopManager.Instance.spawnSfxVolume);
                        if (CoopManager.Instance.spawnAnimationFx != null)
                        {
                            GameObject light = UnityEngine.Object.Instantiate(CoopManager.Instance.spawnAnimationFx, goat.transform.parent);
                            light.transform.position = goat.transform.position;
                            UnityEngine.Object.Destroy(light, 3f);
                        }
                        CameraManager.shakeCamera(2f);
                    }
                    // A little later, so that the first frame is already the new animation, on the host's side after a trip through the network.
                    else if (step == 3 && at >= 1.97f)
                    {
                        step++;
                        Reveal();
                    }
                    // Native ends it at 3.9 seconds, finished or not, with the camera on its way elsewhere. Here everybody is looking.
                    else if (step == 4 && (!acts || at >= 3.9f && (at >= LongestShow || HasPlayed(own))))
                    {
                        finished = true;
                        break;
                    }
                    yield return null;
                }
            }

            string why = finished || own == null ? "somebody is gone" : $"{own.state.CURRENT_STATE}, dark {MMTransition.IsPlaying}, scene {_runtime.NativeSequencePlaying}, menus {(global::Lamb.UI.UIMenuBase.ActiveMenus.Count)}, fight {IsFighting()}";
            Reveal();
            _show = null;
            // Whatever interrupted it owns the player and the camera now.
            if (acts && own != null && own.state.CURRENT_STATE == StateMachine.State.CustomAnimation && !Interrupted(own, drop, acts))
            {
                own.state.CURRENT_STATE = StateMachine.State.Idle;
                if (!drop) GameManager.GetInstance().CameraResetTargetZoom();
            }
            Release();
            if (finished) Shown++;
            _log.Info(finished ? "[ARRIVAL] The Goat has arrived." : $"[ARRIVAL] The Goat has arrived, cut short: {why}.");
        }

        private static bool HasPlayed(PlayerFarming own)
        {
            Spine.TrackEntry track = own.Spine.AnimationState?.GetCurrent(0);
            return track == null || track.Loop || track.IsComplete;
        }

        private bool Interrupted(PlayerFarming own, bool drop, bool acts) =>
            acts && (!Host ? !IsHeld(own.state.CURRENT_STATE) : own.state.CURRENT_STATE != StateMachine.State.CustomAnimation) ||
            MMTransition.IsPlaying || _runtime.NativeSequencePlaying || !drop && (global::Lamb.UI.UIMenuBase.ActiveMenus.Count > 0 ||
            // A room that has only just loaded for the guest may still hold enemies beaten long ago.
            Host && IsFighting());

        private static bool IsHeld(StateMachine.State state) => state == StateMachine.State.CustomAnimation || state == StateMachine.State.Idle || state == StateMachine.State.Moving ||
            state == StateMachine.State.InActive;

        private static void Play(string sound) => AudioManager.Instance.PlayOneShot(sound);
    }
}
