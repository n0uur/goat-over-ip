using System;
using System.Collections.Generic;
using GoatOverIP.Core.Net;
using GoatOverIP.Core.Session;
using MMTools;
using Rewired;
using Spine;
using Unify.Input;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    public sealed class RemotePlayerController
    {
        private Indicator _hintsFor;
        private readonly FileLogger _log;
        private readonly SessionState _session;

        private bool _spawnRequested;
        private float _lastSpawnAttemptTime;
        private Vector3 _targetPos;
        private Vector3 _velocity;
        private float _targetFacingAngle;
        private string _lastAppliedAnim = string.Empty;
        private bool _hasTargetPos;
        // The one-shot animations of this player, counted for the partner, and of the partner as far as shown here.
        private byte _plays, _shownPlay;
        private TrackEntry _playing;
        private float _playedFor;
        private byte _aim;

        public PlayerFarming LocalPlayer { get; private set; }
        public PlayerFarming RemotePlayer { get; private set; }

        public RemotePlayerController(FileLogger log, SessionState session)
        {
            _log = log;
            _session = session;
        }

        public bool IsLocalPlayer(PlayerFarming pf)
        {
            if (pf == null) return false;
            if (!_session.IsActive) return true;
            RefreshPlayerReferences();
            return pf == LocalPlayer;
        }

        public bool IsRemotePlayer(PlayerFarming pf)
        {
            if (pf == null || !_session.IsActive) return false;
            RefreshPlayerReferences();
            return RemotePlayer != null && pf == RemotePlayer;
        }

        public void Reset()
        {
            _spawnRequested = false;
            _hasTargetPos = false;
            _lastAppliedAnim = string.Empty;
            LocalPlayer = null;
            RemotePlayer = null;
        }

        public void Tick(float deltaTime)
        {
            if (!_session.IsActive || _session.Phase != ConnectionPhase.InGame)
            {
                return;
            }

            if (MMTransition.IsPlaying || UnityEngine.SceneManagement.SceneManager.GetActiveScene().name == "BufferScene")
            {
                return;
            }

            if (PlayerFarming.players == null || PlayerFarming.players.Count == 0)
            {
                return;
            }

            bool needTwoPlayers = _session.IsClient || _session.HasRemotePlayers;
            if (needTwoPlayers && PlayerFarming.players.Count < 2)
            {
                TrySpawnGoatAvatar();
            }

            RefreshPlayerReferences();
            CountPlays();

            if (LocalPlayer != null)
            {
                EnsureLocalOwnership();
                if (!Plugin.Runtime.NativeSequencePlaying) EnforceIndependentCamera();
            }

            if (RemotePlayer != null && !RemotePlayer.GoToAndStopping && !ScriptedMovement)
            {
                DriveRemoteAvatar(deltaTime);
            }
            DressLamb();
        }

        private PlayerFarming _dressed;
        private int _worn;

        // The menu that changes the fleece also dresses the Lamb, but only on the machine it is open on.
        private void DressLamb()
        {
            if (_session.IsHost || RemotePlayer == null || !RemotePlayer.isLamb || RemotePlayer.simpleSpineAnimator == null) return;
            int look = DataManager.Instance.PlayerVisualFleece;
            bool same = _dressed == RemotePlayer && _worn == look, first = _dressed != RemotePlayer;
            _dressed = RemotePlayer;
            _worn = look;
            // A new body comes dressed.
            if (same || first) return;
            RemotePlayer.SetSkin();
        }

        internal void SpawnGoat()
        {
            _spawnRequested = false;
            TrySpawnGoatAvatar();
            RefreshPlayerReferences();
        }

        private void TrySpawnGoatAvatar()
        {
            if (CoopManager.Instance == null || PlayerFarming.players == null || PlayerFarming.players.Count == 0)
            {
                return;
            }

            if (_spawnRequested && Time.unscaledTime - _lastSpawnAttemptTime < 2.0f)
            {
                return;
            }

            _spawnRequested = true;
            _lastSpawnAttemptTime = Time.unscaledTime;

            try
            {
                CoopManager.Instance.temporaryDisableRemoval = true;
                CoopManager.CoopActive = true;

                PlayerFarming lamb = FindPlayerByLamb(isLamb: true) ?? PlayerFarming.players[0];
                GameObject goatObj = CoopManager.Instance.CreateCoopPlayer(1);
                if (goatObj == null)
                {
                    _log.Warn("CoopManager.CreateCoopPlayer(1) returned null.");
                    return;
                }

                Vector3 spawnPos = _hasTargetPos && !_session.LocalIsLamb
                    ? _targetPos + new Vector3(1.5f, 0f, 0f)
                    : lamb.transform.position + new Vector3(1.5f, 0f, 0f);

                goatObj.transform.position = spawnPos;
                goatObj.transform.parent = lamb.transform.parent;

                PlayerFarming goat = goatObj.GetComponent<PlayerFarming>();
                if (goat == null)
                {
                    _log.Error("Spawned COOP PLAYER1 GameObject has no PlayerFarming component.");
                    return;
                }

                goat.isLamb = false;
                goat.playerID = 1;
                goat.Init();
                goatObj.SetActive(true);

                if (!PlayerFarming.players.Contains(goat))
                {
                    PlayerFarming.players.Add(goat);
                }

                MeshRenderer spineRenderer = goat.Spine != null ? goat.Spine.GetComponent<MeshRenderer>() : null;
                if (spineRenderer != null)
                {
                    spineRenderer.enabled = true;
                }

                if (goat.hudHearts != null)
                {
                    goat.hudHearts.gameObject.SetActive(true);
                }

                goat.SetSkin();
                PlayerFarming.RefreshPlayersCount();
                CoopManager.Instance.OnPlayerJoined?.Invoke();
                // As the game does for a player who joins: the hearts of both begin outside of the screen.
                if (_session.IsClient && EncounterSyncService.InDungeon && HUD_Manager.Instance != null) HUD_Manager.Instance.Show(0, Force: true);

                _log.Info($"Spawned Goat avatar synchronously [Role={_session.Role}, PlayersCount={PlayerFarming.players.Count}, Pos={spawnPos:F1}].");
            }
            catch (Exception ex)
            {
                _log.Error($"Failed to spawn Goat avatar: {ex}");
            }
        }

        public void DespawnRemoteOnDisconnect()
        {
            _hasTargetPos = false;
            _spawnRequested = false;
            try
            {
                if (CoopManager.Instance != null && PlayerFarming.players != null && PlayerFarming.players.Count > 1)
                {
                    PlayerFarming goat = FindPlayerByLamb(isLamb: false);
                    if (goat != null)
                    {
                        CoopManager.Instance.temporaryDisableRemoval = false;
                        var lamb = FindPlayerByLamb(true);
                        if (lamb != null)
                        {
                            LocalPlayer = PlayerFarming.Instance = lamb;
                            lamb.gameObject.SetActive(true);
                            if (ReInput.isReady)
                            {
                                lamb.rewiredPlayer = RewiredInputManager.GetPlayer(0);
                                lamb.canUseKeyboard = lamb.rewiredPlayer?.controllers.hasKeyboard == true;
                            }
                        }
                        CoopManager.Instance.RemoveCoopPlayer(goat, instant: true, disengagePlayer: false, withDelay: false);
                        CoopManager.CoopActive = false;
                        CoopManager.EnableCoopBlockers(false, true);
                        _log.Info("Restored single-player controls.");
                    }
                }
            }
            catch (Exception ex)
            {
                _log.Warn($"Non-fatal error while despawning Goat avatar: {ex.Message}");
            }

            LocalPlayer = FindPlayerByLamb(isLamb: true);
            RemotePlayer = null;
        }

        private void RefreshPlayerReferences()
        {
            // The list is short of the partner for a moment.
            if (FishingAlone.Active) return;
            if (PlayerFarming.players == null || PlayerFarming.players.Count == 0)
            {
                LocalPlayer = null;
                RemotePlayer = null;
                return;
            }

            PlayerFarming lamb = FindPlayerByLamb(isLamb: true) ?? PlayerFarming.players[0];
            PlayerFarming goat = FindPlayerByLamb(isLamb: false);

            if (_session.LocalIsLamb)
            {
                LocalPlayer = lamb;
                RemotePlayer = goat;
            }
            else
            {
                // Never publish Lamb's transient spawn state as Goat's.
                LocalPlayer = goat;
                RemotePlayer = lamb;
            }
        }

        private static PlayerFarming FindPlayerByLamb(bool isLamb)
        {
            if (PlayerFarming.players == null) return null;
            for (int i = 0; i < PlayerFarming.players.Count; i++)
            {
                PlayerFarming pf = PlayerFarming.players[i];
                if (pf != null && pf.isLamb == isLamb)
                {
                    return pf;
                }
            }
            return null;
        }

        private void EnsureLocalOwnership()
        {
            if (CoopManager.Instance != null)
            {
                CoopManager.Instance.temporaryDisableRemoval = true;
            }

            if (PlayerFarming.Instance != LocalPlayer && !Plugin.Runtime.NativeSequencePlaying)
            {
                PlayerFarming.Instance = LocalPlayer;
            }

            // Always bind primary Rewired Player (0 = keyboard/mouse/main gamepad) to our LOCAL player!
            if (ReInput.isReady)
            {
                Player primary = RewiredInputManager.GetPlayer(0);
                if (primary != null && LocalPlayer.rewiredPlayer != primary)
                {
                    LocalPlayer.rewiredPlayer = primary;
                    LocalPlayer.canUseKeyboard = primary.controllers.hasKeyboard;
                    _hintsFor = null;
                }
                // The hints under the player draw their key and face once, before the controls above belong to this player.
                if (LocalPlayer.indicator != null && LocalPlayer.indicator != _hintsFor)
                {
                    _hintsFor = LocalPlayer.indicator;
                    foreach (MMTools.MMControlPrompt hint in _hintsFor.GetComponentsInChildren<MMTools.MMControlPrompt>(includeInactive: true))
                    {
                        hint.playerFarming = LocalPlayer;
                        hint.ForceUpdate();
                    }
                }
            }

            if (RemotePlayer != null)
            {
                // Remote player never reads local controls.
                RemotePlayer.rewiredPlayer = null;
                RemotePlayer.canUseKeyboard = false;
                if (RemotePlayer.interactor != null)
                {
                    RemotePlayer.interactor.HideIndicator();
                }
            }
        }

        private void EnforceIndependentCamera()
        {
            CameraFollowTarget cam = CameraFollowTarget.Instance;
            if (cam == null || LocalPlayer == null || LocalPlayer.CameraBone == null)
            {
                return;
            }

            // Strip any camera target belonging to the remote player (CameraBone, root, or child).
            if (RemotePlayer != null && cam.targets != null)
            {
                for (int i = cam.targets.Count - 1; i >= 0; i--)
                {
                    GameObject go = cam.targets[i]?.gameObject;
                    if (go != null && (go == RemotePlayer.gameObject || go == RemotePlayer.CameraBone || go.GetComponentInParent<PlayerFarming>(includeInactive: true) == RemotePlayer))
                    {
                        cam.targets.RemoveAt(i);
                    }
                }
            }

            if (!cam.Contains(LocalPlayer.CameraBone) && !LetterBox.IsPlaying && !MMConversation.isPlaying && !GameManager.overridePlayerPosition)
            {
                cam.AddTarget(LocalPlayer.CameraBone, 1f);
            }

            PlayerFarming.AllCoopPlayersInCamera = false;
        }

        // A scene both watch moves both avatars. During a private one the partner simply carries on.
        private static bool ScriptedMovement => Plugin.Runtime.CutsceneSync.IsPlaying && !Plugin.Runtime.CutsceneSync.IsMirroring;

        public void ApplyRemoteState(PlayerStatePacket state)
        {
            _targetPos = new Vector3(state.PosX, state.PosY, state.PosZ);
            _velocity = new Vector3(state.VelX, state.VelY, 0f);
            _targetFacingAngle = state.FacingAngle;
            _hasTargetPos = true;

            if (RemotePlayer == null || RemotePlayer.GoToAndStopping || ScriptedMovement)
            {
                return;
            }

            // Show or hide remote avatar depending on whether both players are in the same FollowerLocation.
            bool sameLocation = state.Location == (int)PlayerFarming.Location;
            if (RemotePlayer.gameObject.activeSelf != sameLocation)
            {
                RemotePlayer.gameObject.SetActive(sameLocation);
            }

            if (!sameLocation)
            {
                // Inactive avatars in another location must not trip CoopManager's door blockers here.
                if (RemotePlayer.state != null && (RemotePlayer.state.CURRENT_STATE == StateMachine.State.InActive ||
                    RemotePlayer.state.CURRENT_STATE == StateMachine.State.CustomAnimation))
                    RemotePlayer.state.CURRENT_STATE = StateMachine.State.Idle;
                return;
            }

            float dist = Vector3.Distance(RemotePlayer.transform.position, _targetPos);
            if (dist > 6f)
            {
                RemotePlayer.transform.position = _targetPos;
            }

            TrackEntry before = RemotePlayer.Spine != null ? RemotePlayer.Spine.AnimationState?.GetCurrent(0) : null;
            string beforeName = before?.Animation?.Name;
            float beforeTime = before?.TrackTime ?? 0f;
            if (RemotePlayer.state != null)
            {
                RemotePlayer.state.facingAngle = state.FacingAngle;
                RemotePlayer.state.LookAngle = state.FacingAngle;
                StateMachine.State targetState = (StateMachine.State)state.StateMachineState;
                if (RemotePlayer.state.CURRENT_STATE != targetState)
                {
                    RemotePlayer.state.CURRENT_STATE = targetState;
                    // The native animator answers that with an animation of its own. A step between two updates begins and ends with the
                    // same one over there, so it has to be put back here. One that plays only once goes on where it was.
                    if (state.SpineLoop) _lastAppliedAnim = string.Empty;
                    else if (beforeName == state.SpineAnim && state.SpinePlay == _shownPlay && !RemotePlayer.state.LockStateChanges &&
                        RemotePlayer.Spine?.AnimationState?.GetCurrent(0) is TrackEntry now && now.Animation?.Name != beforeName)
                        RemotePlayer.Spine.AnimationState.SetAnimation(0, beforeName, false).TrackTime = beforeTime;
                }
            }

            RemotePlayer.CarryingDeadFollowerID = state.CarryingDeadFollowerId;

            if (RemotePlayer.Spine != null)
            {
                if (Mathf.Abs(state.SpineScaleX) > 0.01f)
                {
                    RemotePlayer.Spine.skeleton.ScaleX = state.SpineScaleX;
                }

                // Falling and being revived are played by the game itself on both machines. What the partner still did a moment
                // earlier must not cut in.
                bool scripted = RemotePlayer.state != null && RemotePlayer.state.LockStateChanges &&
                    RemotePlayer.state.CURRENT_STATE == StateMachine.State.CustomAnimation;
                // The partner may finish a moment later than here, which is no reason to begin the same animation again.
                bool again = !state.SpineLoop && state.SpinePlay != _shownPlay;
                _shownPlay = state.SpinePlay;
                if (scripted) _lastAppliedAnim = RemotePlayer.Spine.AnimationState?.GetCurrent(0)?.Animation?.Name ?? string.Empty;
                else if (!string.IsNullOrEmpty(state.SpineAnim) && (again || state.SpineAnim != _lastAppliedAnim || state.SpineLoop && IsElsewhere(state.SpineAnim)))
                {
                    try
                    {
                        TrackEntry current = RemotePlayer.Spine.AnimationState?.GetCurrent(0);
                        // A curse or shot repeated here has begun it already.
                        if (current == null || current.Animation == null || current.Animation.Name != state.SpineAnim || again && current.TrackTime > JustBegun)
                        {
                            RemotePlayer.Spine.AnimationState?.SetAnimation(0, state.SpineAnim, state.SpineLoop);
                        }
                        _lastAppliedAnim = state.SpineAnim;
                    }
                    catch
                    {
                        // Ignore unknown animation names across differing skins.
                    }
                }
            }
            ShowAim(state);
        }

        private const float JustBegun = 0.2f;

        // The native animator answers a new state a moment later, with what it thinks belongs to it.
        private bool IsElsewhere(string name)
        {
            TrackEntry current = RemotePlayer.Spine.AnimationState?.GetCurrent(0);
            return current?.Animation != null && current.Loop && current.Animation.Name != name && current.TrackTime > JustBegun;
        }

        private void CountPlays()
        {
            TrackEntry track = LocalPlayer != null && LocalPlayer.Spine != null ? LocalPlayer.Spine.AnimationState?.GetCurrent(0) : null;
            float time = track?.TrackTime ?? 0f;
            // Finished entries are used again by the animation library, so the clock has to be watched too.
            if (track != null && !track.Loop && (track != _playing || time < _playedFor)) _plays++;
            _playing = track;
            _playedFor = time;
        }

        private static List<CurseChargeBar> Arrows(PlayerFarming player, byte aim) =>
            aim == 1 ? player.CurseChargeBars : aim == 2 ? player.HeavyChargeBars : player.WeaponChargeBars;

        private static void ReadAim(PlayerFarming player, ref PlayerStatePacket packet)
        {
            for (byte aim = 1; aim <= 3; aim++)
            {
                List<CurseChargeBar> arrows = Arrows(player, aim);
                if (arrows == null || arrows.Count == 0 || arrows[0] == null || !arrows[0].gameObject.activeSelf) continue;
                Transform arrow = arrows[0].AimingRecticule.transform;
                packet.Aim = aim;
                packet.AimScaleX = arrow.localScale.x;
                packet.AimScaleY = arrow.localScale.y;
                packet.AimAngle = arrow.eulerAngles.z;
                return;
            }
        }

        private void ShowAim(PlayerStatePacket state)
        {
            if (_aim != 0 && _aim != state.Aim) foreach (CurseChargeBar arrow in Arrows(RemotePlayer, _aim)) arrow.HideProjectileCharge();
            _aim = state.Aim <= 3 ? state.Aim : (byte)0;
            if (_aim == 0) return;
            if (_aim == 1 && RemotePlayer.currentCurse == EquipmentType.None) return;
            if (_aim == 1) RemotePlayer.ShowProjectileChargeBars();
            else if (_aim == 2) RemotePlayer.ShowHeavyAttackProjectileChargeBars();
            else RemotePlayer.ShowWeaponChargeBars();
            Arrows(RemotePlayer, _aim)[0].SetAimingRecticuleScaleAndRotation(new Vector3(state.AimScaleX, state.AimScaleY, 1f), new Vector3(0f, 0f, state.AimAngle));
        }

        /// <summary>At once, when they are in this place already.</summary>
        internal void PutWhereTheyAre(PlayerFarming avatar)
        {
            // Not what was applied last: that stops while the screen is dark.
            if (!(_session.GetPrimaryRemote() is RemotePlayerInfo info) || !info.HasState || info.LastState.Location != (int)PlayerFarming.Location) return;
            _targetPos = new Vector3(info.LastState.PosX, info.LastState.PosY, info.LastState.PosZ);
            _hasTargetPos = true;
            avatar.transform.position = _targetPos;
        }

        private void DriveRemoteAvatar(float deltaTime)
        {
            if (!_hasTargetPos || !RemotePlayer.gameObject.activeSelf)
            {
                return;
            }

            // Smooth exponential interpolation with slight velocity lead.
            float t = 1f - Mathf.Exp(-18f * Mathf.Clamp(deltaTime, 0.001f, 0.1f));
            Vector3 next = Vector3.Lerp(RemotePlayer.transform.position, _targetPos, t);
            RemotePlayer.transform.position = next;

            if (RemotePlayer.state != null)
            {
                RemotePlayer.state.facingAngle = _targetFacingAngle;
            }
        }

        public PlayerStatePacket CaptureLocalState(uint sequence, bool isInLocalMenu)
        {
            PlayerFarming pf = LocalPlayer ?? PlayerFarming.Instance;
            if (pf == null)
            {
                return new PlayerStatePacket
                {
                    PlayerId = _session.LocalPlayerId,
                    Sequence = sequence,
                    Location = (int)PlayerFarming.Location,
                    IsInLocalMenu = isInLocalMenu
                };
            }

            Vector3 pos = pf.transform.position;
            string animName = string.Empty;
            bool animLoop = true;
            float scaleX = 1f;

            if (pf.Spine != null)
            {
                if (pf.Spine.skeleton != null)
                {
                    scaleX = pf.Spine.skeleton.ScaleX;
                }
                TrackEntry track = pf.Spine.AnimationState?.GetCurrent(0);
                if (track != null && track.Animation != null)
                {
                    animName = track.Animation.Name;
                    animLoop = track.Loop;
                }
            }

            float velX = 0f;
            float velY = 0f;
            if (pf.playerController != null)
            {
                velX = pf.playerController.xDir;
                velY = pf.playerController.yDir;
            }

            var packet = new PlayerStatePacket
            {
                PlayerId = _session.LocalPlayerId,
                Sequence = sequence,
                PosX = pos.x,
                PosY = pos.y,
                PosZ = pos.z,
                VelX = velX,
                VelY = velY,
                FacingAngle = pf.state != null ? pf.state.facingAngle : 0f,
                StateMachineState = pf.state != null ? (int)pf.state.CURRENT_STATE : 0,
                SpineAnim = animName,
                SpineLoop = animLoop,
                SpineScaleX = scaleX,
                CarryingDeadFollowerId = pf.CarryingDeadFollowerID,
                Location = (int)PlayerFarming.Location,
                IsInLocalMenu = isInLocalMenu,
                SpinePlay = _plays
            };
            ReadAim(pf, ref packet);
            return packet;
        }

        public bool TryWarpLocalToPartner()
        {
            if (LocalPlayer == null || RemotePlayer == null)
            {
                return false;
            }

            if (LocationManager.LocationIsDungeon(PlayerFarming.Location))
            {
                return false;
            }

            if (!RemotePlayer.gameObject.activeSelf)
            {
                return false;
            }

            Vector3 target = RemotePlayer.transform.position + new Vector3(1.0f, 0f, 0f);
            LocalPlayer.transform.position = target;
            if (CameraFollowTarget.Instance != null)
            {
                CameraFollowTarget.Instance.SnapTo(target);
            }
            return true;
        }
    }
}
