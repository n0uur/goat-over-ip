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

        private bool _panelVisible, _wasPlaying, _asked;
        private bool _useSteamMode = true;
        private string _ipInput = "127.0.0.1";
        private string _portInput = ProtocolConstants.DefaultPort.ToString();
        private string _lobbyCodeInput = string.Empty;

        private GUIStyle _boxStyle;
        private GUIStyle _titleStyle;
        private GUIStyle _labelStyle;
        private GUIStyle _badgeStyle;
        private GUIStyle _toastStyle;

        public void Initialize(MultiplayerRuntime runtime, LaunchOptions options)
        {
            _runtime = runtime;
            _options = options;
            _panelVisible = false;
            _ipInput = string.IsNullOrEmpty(options.AutoIp) ? "127.0.0.1" : options.AutoIp;
            _portInput = options.AutoPort.ToString();
            _useSteamMode = !options.DisableSteam;
        }

        private void Update()
        {
            if (_options != null && Input.GetKeyDown(_options.ToggleUiKey.Value))
            {
                _panelVisible = !_panelVisible;
                _asked = true;
            }
            // The game's own menus lead to the same things. The panel comes by itself only when they fail.
            if (!_asked && _runtime?.Menu != null && !_wasPlaying) _panelVisible = !_runtime.Menu.Available && _options.ShowOverlayOnStart.Value;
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
        }

        private void OnGUI()
        {
            if (_runtime == null || _runtime.Session == null) return;
            EnsureStyles();

            // Only when the game's own look cannot be had.
            if (!_runtime.Menu.Available || _runtime.Hud.Failed) DrawToast();
            if (_runtime.Hud.Failed)
            {
                DrawPauseBanner();
                DrawCrusadeRoomAndTempleBanners();
            }

            // Once, when both are in the game: it covers the hearts.
            bool playing = _runtime.Session.Phase == ConnectionPhase.InGame && _runtime.Session.HasRemotePlayers;
            if (playing && !_wasPlaying && _runtime.Arrival.Over)
            {
                _wasPlaying = true;
                if (_panelVisible && !_runtime.Menu.Available) _runtime.ShowToast($"Press {_options.ToggleUiKey.Value} for the connection panel.", 5f);
                _panelVisible = false;
            }
            else if (!playing) _wasPlaying = false;

            if (!_panelVisible && playing) return;
            if (!_panelVisible && _runtime.Menu.Available) return;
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
                        GUILayout.Label("Or accept a Steam invite.", _labelStyle);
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
                    GUILayout.Label("To host, load your save first.", _labelStyle);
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
                        _runtime.ShowToast("Lobby code copied.");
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
                    _runtime.Leave();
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

            byte me = _runtime.Session.LocalPlayerId;
            string partner = _runtime.Session.GetPrimaryRemote()?.Name ?? "your partner";

            SplitLocationSyncService places = _runtime.SplitLocationSync;
            PendingTempleProposal temple = places?.Temple?.ActiveProposal;
            if (temple != null)
            {
                if (temple.ProposerPlayerId == me)
                    DrawWait(temple.AtDoor ? $"Waiting for {partner} at the Temple door" : $"Waiting for {partner} to come to the Temple", "Stop waiting", null,
                        () => places.RespondToTempleProposal(accepted: false));
                else
                    DrawWait(temple.AtDoor ? $"{temple.ProposerName} is waiting at the Temple door. Meet there to go in." : $"{temple.ProposerName} wants to hold a ceremony",
                        "Decline", temple.AtDoor ? null : "Go to the Temple", () => places.RespondToTempleProposal(accepted: false),
                        () => places.RespondToTempleProposal(accepted: true));
                return;
            }

            CrusadeSyncService crusade = _runtime.CrusadeSync;
            if (crusade == null) return;
            PendingCrusadeProposal gate = crusade.Coordinator.ActiveProposal;
            if (gate != null)
            {
                bool mine = gate.ProposerPlayerId == me;
                DrawWait(mine ? $"Waiting for {partner} at the crusade gate" : $"{gate.ProposerName} is waiting at the crusade gate",
                    mine ? "Stop waiting" : "Decline", null, () => crusade.RespondToActiveProposal(accepted: false));
                return;
            }

            RoomWaitPacket door = crusade.ActiveRoomWait;
            if (!door.Active) return;
            string side = ((Door.Direction)door.Exit.Direction).ToString().ToLowerInvariant();
            if (door.PlayerId == me) DrawWait($"Waiting for {partner} at the {side} door", "Stop waiting", null, crusade.DeclineRoom);
            else DrawWait($"{door.InitiatorName} is waiting at the {side} door. Meet there to go on.", "Decline", null, crusade.DeclineRoom);
        }

        private void DrawWait(string text, string no, string yes, System.Action onNo, System.Action onYes = null)
        {
            GUILayout.BeginArea(new Rect((Screen.width - 460f) * 0.5f, 60f, 460f, 68f), _boxStyle);
            GUILayout.Label(text, _titleStyle);
            GUILayout.BeginHorizontal();
            if (yes != null && GUILayout.Button(yes)) onYes?.Invoke();
            if (GUILayout.Button(no)) onNo();
            GUILayout.EndHorizontal();
            GUILayout.EndArea();
        }

        private void DrawPauseBanner()
        {
            SessionState s = _runtime.Session;
            if (!s.IsActive || s.Phase != ConnectionPhase.InGame) return;

            if (s.PausedMask != 0 && !s.WorldFrozenByPause)
            {
                Rect banner = new Rect((Screen.width - 340f) * 0.5f, Screen.height - 46f, 340f, 30f);
                GUI.Box(banner, "The world stops when you both pause", _badgeStyle);
            }
        }
    }
}
