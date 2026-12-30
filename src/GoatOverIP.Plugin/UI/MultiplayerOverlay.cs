using GoatOverIP.Core.Net;
using GoatOverIP.Core.Session;
using GoatOverIP.Core.Sync;
using GoatOverIP.Plugin.Config;
using GoatOverIP.Plugin.Runtime;
using UnityEngine;

namespace GoatOverIP.Plugin.UI
{
    public sealed class MultiplayerOverlay : MonoBehaviour
    {
        private MultiplayerRuntime _runtime;
        private LaunchOptions _options;

        private bool _panelVisible = true;
        private bool _useSteamMode = true;
        private string _ipInput = "127.0.0.1";
        private string _portInput = ProtocolConstants.DefaultPort.ToString();
        private string _lobbyCodeInput = string.Empty;

        private GUIStyle _boxStyle;
        private GUIStyle _titleStyle;
        private GUIStyle _labelStyle;
        private GUIStyle _badgeStyle;
        private GUIStyle _toastStyle;
        private GUIStyle _arrowStyle;

        public void Initialize(MultiplayerRuntime runtime, LaunchOptions options)
        {
            _runtime = runtime;
            _options = options;
            _panelVisible = options.ShowOverlayOnStart.Value;
            _ipInput = string.IsNullOrEmpty(options.AutoIp) ? "127.0.0.1" : options.AutoIp;
            _portInput = options.AutoPort.ToString();
            _useSteamMode = !options.DisableSteam;
        }

        private void Update()
        {
            if (_options != null && Input.GetKeyDown(_options.ToggleUiKey.Value))
            {
                _panelVisible = !_panelVisible;
            }
        }

        private void EnsureStyles()
        {
            if (_boxStyle != null) return;

            _boxStyle = new GUIStyle(GUI.skin.box)
            {
                padding = new RectOffset(10, 10, 8, 8)
            };
            _titleStyle = new GUIStyle(GUI.skin.label)
            {
                fontStyle = FontStyle.Bold,
                fontSize = 13
            };
            _labelStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 12
            };
            _badgeStyle = new GUIStyle(GUI.skin.box)
            {
                fontSize = 12,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter
            };
            _toastStyle = new GUIStyle(GUI.skin.box)
            {
                fontSize = 14,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter
            };
            _arrowStyle = new GUIStyle(GUI.skin.box)
            {
                fontSize = 12,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter
            };
        }

        private void OnGUI()
        {
            if (_runtime == null || _runtime.Session == null) return;
            EnsureStyles();

            DrawToast();
            DrawPartnerAwarenessAndPauseBanner();
            DrawCrusadeRoomAndTempleBanners();

            if (!_panelVisible)
            {
                GUI.Box(new Rect(10, 10, 210, 26), $"GoIP [{_options.ToggleUiKey.Value}]: {_runtime.Session.StatusMessage}", _badgeStyle);
                return;
            }

            SessionState s = _runtime.Session;
            bool steamReady = _runtime.IsSteamAvailable;
            float panelHeight = s.IsActive
                ? (string.IsNullOrEmpty(_runtime.SteamLobbyCode) ? 165f : 210f)
                : 215f;

            Rect rect = new Rect(10, 10, 315, panelHeight);
            GUILayout.BeginArea(rect, _boxStyle);

            GUILayout.BeginHorizontal();
            GUILayout.Label($"Goat over IP v{Plugin.DisplayVersion} ({_options.ToggleUiKey.Value})", _titleStyle);
            GUILayout.FlexibleSpace();
            int ping = _runtime.CurrentPingMs;
            if (s.IsActive && ping >= 0)
            {
                GUILayout.Label($"{ping} ms", _labelStyle);
            }
            GUILayout.EndHorizontal();

            GUILayout.Label($"Status: {s.StatusMessage}", _labelStyle);

            if (!s.IsActive)
            {
                GUILayout.BeginHorizontal();
                if (GUILayout.Button(_useSteamMode ? "[Steam Friends/P2P]" : "Steam Friends/P2P"))
                {
                    _useSteamMode = true;
                }
                if (GUILayout.Button(!_useSteamMode ? "[Direct IP / LAN]" : "Direct IP / LAN"))
                {
                    _useSteamMode = false;
                }
                GUILayout.EndHorizontal();

                GUILayout.Space(4);

                if (_useSteamMode)
                {
                    if (!steamReady)
                    {
                        GUILayout.Label("Steam not detected. Use Direct IP/LAN tab.", _labelStyle);
                    }
                    else
                    {
                        if (GUILayout.Button("Host Steam Lobby (Friends)"))
                        {
                            _runtime.StartHostSteam();
                        }

                        GUILayout.Space(3);
                        GUILayout.BeginHorizontal();
                        GUILayout.Label("Code:", _labelStyle, GUILayout.Width(38));
                        _lobbyCodeInput = GUILayout.TextField(_lobbyCodeInput);
                        if (GUILayout.Button("Join", GUILayout.Width(52)))
                        {
                            _runtime.StartClientSteam(_lobbyCodeInput);
                        }
                        GUILayout.EndHorizontal();
                        GUILayout.Label("Or accept a Steam Friend invite anytime!", _labelStyle);
                    }
                }
                else
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.Label("IP:", _labelStyle, GUILayout.Width(24));
                    _ipInput = GUILayout.TextField(_ipInput, GUILayout.Width(155));
                    GUILayout.Label("Port:", _labelStyle, GUILayout.Width(32));
                    _portInput = GUILayout.TextField(_portInput, GUILayout.Width(60));
                    GUILayout.EndHorizontal();

                    GUILayout.Space(4);
                    GUILayout.BeginHorizontal();
                    if (GUILayout.Button("Host UDP"))
                    {
                        if (int.TryParse(_portInput, out int port))
                        {
                            _runtime.StartHost(port);
                        }
                    }
                    if (GUILayout.Button("Join UDP"))
                    {
                        if (int.TryParse(_portInput, out int port))
                        {
                            _runtime.StartClient(_ipInput.Trim(), port);
                        }
                    }
                    GUILayout.EndHorizontal();
                    GUILayout.Label("Host: load your save first, then click Host.", _labelStyle);
                }
            }
            else
            {
                string roleText = s.IsHost ? "Host (Lamb)" : "Client (Goat)";
                string transportTag = _runtime.ActiveSteamTransport != null ? "Steam P2P" : "UDP";
                GUILayout.Label($"Role: {roleText} | Net: {transportTag}", _labelStyle);

                RemotePlayerInfo partner = s.GetPrimaryRemote();
                if (partner != null)
                {
                    string locName = ((FollowerLocation)partner.Location).ToString();
                    string menuTag = partner.IsInLocalMenu ? " [Menu]" : (partner.IsPaused ? " [Paused]" : string.Empty);
                    GUILayout.Label($"Partner: {partner.Name} @ {locName}{menuTag}", _labelStyle);
                }

                string lobbyCode = _runtime.SteamLobbyCode;
                if (!string.IsNullOrEmpty(lobbyCode) && s.IsHost)
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.Label($"Lobby: {lobbyCode}", _labelStyle);
                    GUILayout.EndHorizontal();
                    GUILayout.BeginHorizontal();
                    if (GUILayout.Button("Copy Lobby Code"))
                    {
                        GUIUtility.systemCopyBuffer = lobbyCode;
                        _runtime.ShowToast("Lobby code copied to clipboard!");
                    }
                    if (GUILayout.Button("Invite Friend"))
                    {
                        _runtime.OpenSteamInviteOverlay();
                    }
                    GUILayout.EndHorizontal();
                }

                GUILayout.BeginHorizontal();
                if (partner != null && !LocationManager.LocationIsDungeon(PlayerFarming.Location))
                {
                    if (GUILayout.Button("Warp to Partner"))
                    {
                        _runtime.SplitLocationSync.TryWarpToPartnerCrossLocation();
                    }
                }
                if (s.IsClient && s.Phase == ConnectionPhase.InGame)
                {
                    if (GUILayout.Button("Resync", GUILayout.Width(65)))
                    {
                        _runtime.RequestResyncFromHost();
                    }
                }
                if (GUILayout.Button("Disconnect", GUILayout.Width(82)))
                {
                    _runtime.Disconnect("User disconnected");
                }
                GUILayout.EndHorizontal();
            }

            GUILayout.EndArea();
        }

        private void DrawToast()
        {
            string toast = _runtime.ActiveToast;
            if (string.IsNullOrEmpty(toast)) return;

            float w = Mathf.Clamp(toast.Length * 9f + 40f, 220f, 540f);
            Rect r = new Rect((Screen.width - w) * 0.5f, 18f, w, 34f);
            GUI.Box(r, toast, _toastStyle);
        }

        private void DrawCrusadeRoomAndTempleBanners()
        {
            if (!_runtime.Session.IsActive) return;

            // 1. Temple Ceremony Ready/Pull Banner (Q8=B, Q13=A)
            PendingTempleProposal templeProp = _runtime.SplitLocationSync?.Temple?.ActiveProposal;
            if (templeProp != null)
            {
                bool isLocal = templeProp.ProposerPlayerId == _runtime.Session.LocalPlayerId;
                Rect banner = new Rect((Screen.width - 430f) * 0.5f, 60f, 430f, 68f);
                GUILayout.BeginArea(banner, _boxStyle);
                if (isLocal)
                {
                    GUILayout.Label("Waiting for partner to join Temple Ceremony...", _titleStyle);
                    if (GUILayout.Button("Cancel"))
                    {
                        _runtime.SplitLocationSync.RespondToTempleProposal(accepted: false);
                    }
                }
                else
                {
                    GUILayout.Label($"{templeProp.ProposerName} is starting a Temple Ceremony!", _titleStyle);
                    GUILayout.BeginHorizontal();
                    if (GUILayout.Button("Join Temple"))
                    {
                        _runtime.SplitLocationSync.RespondToTempleProposal(accepted: true);
                    }
                    if (GUILayout.Button("Decline"))
                    {
                        _runtime.SplitLocationSync.RespondToTempleProposal(accepted: false);
                    }
                    GUILayout.EndHorizontal();
                }
                GUILayout.EndArea();
                return;
            }

            if (_runtime.CrusadeSync == null) return;

            // 2. Crusade Ready-Up Proposal Banner (Q7-1A)
            PendingCrusadeProposal prop = _runtime.CrusadeSync.Coordinator.ActiveProposal;
            if (prop != null)
            {
                bool isLocalProposer = prop.ProposerPlayerId == _runtime.Session.LocalPlayerId;
                Rect banner = new Rect((Screen.width - 420f) * 0.5f, 60f, 420f, 68f);
                GUILayout.BeginArea(banner, _boxStyle);
                if (isLocalProposer)
                {
                    GUILayout.Label($"Waiting for partner to accept Crusade ({(FollowerLocation)prop.Location})...", _titleStyle);
                    if (GUILayout.Button("Cancel Proposal"))
                    {
                        _runtime.CrusadeSync.RespondToActiveProposal(accepted: false);
                    }
                }
                else
                {
                    GUILayout.Label($"{prop.ProposerName} wants to start a Crusade in {(FollowerLocation)prop.Location}", _titleStyle);
                    GUILayout.BeginHorizontal();
                    if (GUILayout.Button("Accept Crusade"))
                    {
                        _runtime.CrusadeSync.RespondToActiveProposal(accepted: true);
                    }
                    if (GUILayout.Button("Decline"))
                    {
                        _runtime.CrusadeSync.RespondToActiveProposal(accepted: false);
                    }
                    GUILayout.EndHorizontal();
                }
                GUILayout.EndArea();
                return;
            }

            // 3. Room Transition 3s Pull Countdown Banner (Q7-2A)
            RoomTransitionCountdownPacket roomCd = _runtime.CrusadeSync.ActiveRoomCountdown;
            if (roomCd.Active)
            {
                Rect banner = new Rect((Screen.width - 380f) * 0.5f, 60f, 380f, 64f);
                GUILayout.BeginArea(banner, _boxStyle);
                GUILayout.Label($"Next room in {roomCd.RemainingSeconds:0.0}s ({roomCd.InitiatorName})", _titleStyle);
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Ready Now"))
                {
                    _runtime.CrusadeSync.ConfirmLocalReadyForPendingRoom();
                }
                if (GUILayout.Button("Cancel"))
                {
                    _runtime.CrusadeSync.CancelLocalRoomReady();
                }
                GUILayout.EndHorizontal();
                GUILayout.EndArea();
            }
        }

        private void DrawPartnerAwarenessAndPauseBanner()
        {
            SessionState s = _runtime.Session;
            if (!s.IsActive || s.Phase != ConnectionPhase.InGame) return;

            if (s.PausedMask != 0 && !s.WorldFrozenByPause)
            {
                Rect banner = new Rect((Screen.width - 340f) * 0.5f, Screen.height - 46f, 340f, 30f);
                GUI.Box(banner, "World running (both players must pause to freeze)", _badgeStyle);
            }

            PlayerFarming remote = _runtime.RemotePlayers?.RemotePlayer;
            Camera mainCam = Camera.main;
            if (remote == null || !remote.gameObject.activeSelf || mainCam == null) return;

            Vector3 screenPos = mainCam.WorldToScreenPoint(remote.transform.position + Vector3.up * 0.8f);
            bool onScreen = screenPos.z > 0f
                && screenPos.x >= 0f && screenPos.x <= Screen.width
                && screenPos.y >= 0f && screenPos.y <= Screen.height;

            if (onScreen) return;

            if (screenPos.z < 0f)
            {
                screenPos.x = Screen.width - screenPos.x;
                screenPos.y = Screen.height - screenPos.y;
            }

            float guiX = Mathf.Clamp(screenPos.x, 55f, Screen.width - 55f);
            float guiY = Mathf.Clamp(Screen.height - screenPos.y, 40f, Screen.height - 40f);
            RemotePlayerInfo partner = s.GetPrimaryRemote();
            string label = partner != null ? partner.Name : (s.LocalIsLamb ? "Goat" : "Lamb");
            float dist = _runtime.RemotePlayers.LocalPlayer != null
                ? Vector3.Distance(_runtime.RemotePlayers.LocalPlayer.transform.position, remote.transform.position)
                : 0f;

            GUI.Box(new Rect(guiX - 45f, guiY - 14f, 90f, 28f), $"{label} {dist:0}m", _arrowStyle);
        }
    }
}
