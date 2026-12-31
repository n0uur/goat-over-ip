using System;
using System.Collections.Generic;
using GoatOverIP.Core.Net;
using GoatOverIP.Core.Session;
using GoatOverIP.Core.Sync;
using GoatOverIP.Plugin.Config;
using GoatOverIP.Plugin.Net;
using MMBiomeGeneration;
using Steamworks;
using GoatOverIP.Plugin.UI;
using Lamb.UI;
using Lamb.UI.PauseMenu;
using MMTools;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace GoatOverIP.Plugin.Runtime
{
    public sealed class MultiplayerRuntime : MonoBehaviour
    {
        private LaunchOptions _options;
        private FileLogger _log;
        private INetworkTransport _transport;

        public SessionState Session { get; private set; }
        public PauseCoordinator Pause { get; private set; }
        public InteractionSyncService InteractionSync { get; private set; }
        public CutsceneSyncService CutsceneSync { get; private set; }
        public DoorSyncService DoorSync { get; private set; }
        public WeaponSyncService WeaponSync { get; private set; }
        public CultStateSyncService CultState { get; private set; }
        public FollowerSyncService FollowerSync { get; private set; }
        public StructureSyncService StructureSync { get; private set; }
        public EncounterSyncService EncounterSync { get; private set; }
        public LootSyncService LootSync { get; private set; }
        public StorySyncService StorySync { get; private set; }

        public bool NativeSequencePlaying => CutsceneSync?.IsPlaying == true ||
            LetterBox.IsPlaying || (MMConversation.isPlaying && !MMConversation.isBark) || GameManager.overridePlayerPosition;
        public SaveSyncService SaveSync { get; private set; }
        public RemotePlayerController RemotePlayers { get; private set; }
        public WorldSyncService WorldSync { get; private set; }
        public CrusadeSyncService CrusadeSync { get; private set; }
        public CombatSyncService CombatSync { get; private set; }
        public SplitLocationSyncService SplitLocationSync { get; private set; }

        public SteamP2PTransport ActiveSteamTransport => _transport as SteamP2PTransport;
        public bool IsSteamAvailable => SteamP2PTransport.IsSteamReady();
        public string SteamLobbyCode => ActiveSteamTransport != null ? ActiveSteamTransport.LobbyCode : string.Empty;

        private Callback<GameLobbyJoinRequested_t> _steamLobbyInviteCb;
        private bool _steamInviteRegistered;
        public MultiplayerOverlay Overlay { get; private set; }
        public NativeHud Hud { get; private set; }
        public OnlineMenu Menu { get; private set; }
        internal GuestExit Exit { get; private set; }
        private PartnerElsewhere _elsewhere;

        private readonly SnapshotAssembler _snapshotAssembler = new SnapshotAssembler();
        private int _nextTransferId = 1;
        private int _pendingAck;
        private int _sessionGeneration;
        // The world of a connection that was lost while it loaded. Nobody completes it, and its loading screen would never end.
        private bool _abandonedWorld;
        internal AdventureMapSync AdventureMap { get; private set; }
        public SharedChoiceSync SharedChoice { get; private set; }
        public GoatArrival Arrival { get; private set; }
        internal BrokenProps Broken { get; private set; }
        internal CultNotes Notes { get; private set; }
        public PartnerViews Views { get; private set; }
        private uint _playerStateSeq;

        private float _playerSyncTimer;
        private float _followerSyncTimer;
        private float _timeSyncTimer;
        private float _enemySyncTimer;
        private float _combatStateSyncTimer;
        private float _telemetryTimer;
        private int _remoteStatePacketsReceived;
        private bool _lastLocalPaused;
        private bool _lastLocalLoading;
        private bool _autoActionDone;
        private bool _autoSaveLoadTriggered;
        private float _bootTime;
        private float _windowPlacedAt = -1f;
        private bool _windowPlaced;
        private float _lastClientRetryTime = -10f;

        private string _toastText = string.Empty;
        private float _toastExpiresAt;

        public string ActiveToast => Time.unscaledTime < _toastExpiresAt ? _toastText : string.Empty;
        public int CurrentPingMs => _transport != null && _transport.IsRunning ? _transport.GetPingMs(Session.HostPeerId) : -1;
        public int SnapshotProgressPercent => _snapshotAssembler.IsActive && _snapshotAssembler.TotalChunks > 0
            ? Mathf.RoundToInt(100f * _snapshotAssembler.ReceivedChunks / _snapshotAssembler.TotalChunks)
            : 0;

        public bool IsWorldFreezeAllowed
        {
            get
            {
                if (!Session.IsActive || Session.Phase != ConnectionPhase.InGame)
                {
                    return true;
                }
                // A private letterbox or menu must not stop the other player's world. Shared scenes may.
                if (MMTransition.IsPlaying || SaveSync.IsApplyingSnapshot || CutsceneSync.IsPlaying)
                {
                    return true;
                }
                if (Session.IsHost && !Session.HasRemotePlayers)
                {
                    return true;
                }
                return Session.WorldFrozenByPause;
            }
        }

        public void Initialize(LaunchOptions options, FileLogger log)
        {
            _options = options;
            _log = log;
            _bootTime = Time.unscaledTime;

            Session = new SessionState
            {
                LocalPlayerName = options.PlayerName
            };
            Pause = new PauseCoordinator();
            SaveSync = new SaveSyncService(log);
            RemotePlayers = new RemotePlayerController(log, Session);
            InteractionSync = new InteractionSyncService(this, SendToHostOrBroadcast);
            CutsceneSync = new CutsceneSyncService(this, SendToHostOrBroadcast, log);
            DoorSync = new DoorSyncService(this, SendToHostOrBroadcast, log);
            WeaponSync = new WeaponSyncService(this, SendToHostOrBroadcast, log);
            AdventureMap = new AdventureMapSync(this, SendToHostOrBroadcast);
            SharedChoice = new SharedChoiceSync(this, SendToHostOrBroadcast, log);
            Arrival = new GoatArrival(this, SendToHostOrBroadcast, log);
            Broken = new BrokenProps(this);
            Notes = new CultNotes(this, SendToHostOrBroadcast);
            Views = new PartnerViews(this, SendToHostOrBroadcast);
            CultState = new CultStateSyncService(this, SendToHostOrBroadcast, log);
            SaveSync.Shared = cult =>
            {
                CultState.Baseline(cult);
                StructureSync.Baseline(cult);
            };
            FollowerSync = new FollowerSyncService(this, SendToHostOrBroadcast, log);
            StructureSync = new StructureSyncService(this, SendToHostOrBroadcast, SendToPeer, log);
            StructureSync.RecordShared += CultState.OnRecordShared;
            EncounterSync = new EncounterSyncService(this, SendToHostOrBroadcast, log);
            LootSync = new LootSyncService(this, SendToHostOrBroadcast, log);
            StorySync = new StorySyncService(this, SendToHostOrBroadcast, log);
            WorldSync = new WorldSyncService(
                log,
                Session,
                InteractionSync,
                SendToHostOrBroadcast,
                SendToPeer);
            CrusadeSync = new CrusadeSyncService(
                log,
                Session,
                SendToHostOrBroadcast,
                SendToPeer,
                msg => ShowToast(msg));
            CombatSync = new CombatSyncService(
                log,
                Session,
                SendToHostOrBroadcast,
                SendToPeer,
                msg => ShowToast(msg));
            SplitLocationSync = new SplitLocationSyncService(
                log,
                Session,
                SendToHostOrBroadcast,
                SendToPeer,
                msg => ShowToast(msg));

            Hud = gameObject.AddComponent<NativeHud>();
            Hud.Initialize(this);
            Exit = new GuestExit(this, _log);
            _elsewhere = new PartnerElsewhere(this);
            Menu = gameObject.AddComponent<OnlineMenu>();
            Menu.Initialize(this, options);
            Overlay = gameObject.AddComponent<MultiplayerOverlay>();
            Overlay.Initialize(this, options);

            SceneManager.sceneLoaded += OnSceneLoaded;
            Application.runInBackground = true;
        }

        public void Shutdown()
        {
            SceneManager.sceneLoaded -= OnSceneLoaded;
            _steamLobbyInviteCb?.Dispose();
            _steamLobbyInviteCb = null;
            Disconnect("Shutdown");
        }

        public void ShowToast(string message, float durationSeconds = 3.0f)
        {
            _log?.Info($"[TOAST] {message}");
            if (Menu != null && Menu.Say(message, durationSeconds)) return;
            if (Hud != null && Hud.Notify(message, durationSeconds)) return;
            _toastText = message ?? string.Empty;
            _toastExpiresAt = Time.unscaledTime + durationSeconds;
        }

        // ---------------- SESSION LIFECYCLE ----------------

        public bool StartHost(int port)
        {
            Disconnect("Restarting as Host");
            CreateTransport();

            if (!_transport.StartHost(port, maxClients: ProtocolConstants.MaxPlayers - 1))
            {
                Session.StatusMessage = $"Could not open port {port}.";
                _log.Error(Session.StatusMessage);
                ShowToast(Session.StatusMessage);
                return false;
            }

            Session.Role = SessionRole.Host;
            Session.LocalPlayerId = ProtocolConstants.HostPlayerId;
            Session.LocalPlayerName = OwnName("Lamb");
            Session.Phase = IsInPlayableWorld() ? ConnectionPhase.InGame : ConnectionPhase.Connecting;
            Session.StatusMessage = $"Hosting on port {port}";
            Pause.Clear();
            Pause.RegisterPlayer(ProtocolConstants.HostPlayerId);

            _log.Info($"Started Host on UDP :{port} (Scene={SceneManager.GetActiveScene().name}, Phase={Session.Phase}).");
            return true;
        }

        public bool StartHostSteam()
        {
            if (!IsSteamAvailable)
            {
                ShowToast("Steam is not running.");
                return false;
            }

            Disconnect("Restarting as Steam Host");
            SteamP2PTransport steam = CreateSteamTransport();
            if (!steam.StartHost(0, maxClients: ProtocolConstants.MaxPlayers - 1))
            {
                Session.StatusMessage = "Steam could not create a lobby.";
                ShowToast(Session.StatusMessage);
                return false;
            }

            Session.Role = SessionRole.Host;
            Session.LocalPlayerId = ProtocolConstants.HostPlayerId;
            Session.LocalPlayerName = OwnName("Lamb");
            Session.Phase = IsInPlayableWorld() ? ConnectionPhase.InGame : ConnectionPhase.Connecting;
            Session.StatusMessage = "Creating lobby...";
            Pause.Clear();
            Pause.RegisterPlayer(ProtocolConstants.HostPlayerId);
            return true;
        }

        public bool StartClientSteam(string lobbyCode)
        {
            if (!IsSteamAvailable)
            {
                ShowToast("Steam is not running.");
                return false;
            }

            Disconnect("Joining Steam Lobby");
            SteamP2PTransport steam = CreateSteamTransport();
            if (!steam.StartClient(lobbyCode))
            {
                Session.StatusMessage = "That is not a lobby code.";
                ShowToast(Session.StatusMessage);
                return false;
            }

            ConfigureClientSessionMeta("Joining lobby...");
            return true;
        }

        public bool JoinSteamLobby(CSteamID lobbyId)
        {
            if (!IsSteamAvailable || !lobbyId.IsValid()) return false;
            Disconnect("Joining Steam Invite");
            SteamP2PTransport steam = CreateSteamTransport();
            if (!steam.JoinLobby(lobbyId))
            {
                ShowToast("Could not join the lobby.");
                return false;
            }
            ConfigureClientSessionMeta("Joining lobby...");
            return true;
        }

        public void OpenSteamInviteOverlay()
        {
            ActiveSteamTransport?.OpenInviteOverlay();
        }

        public void RequestResyncFromHost()
        {
            if (!Session.IsClient || Session.Phase != ConnectionPhase.InGame || Session.HostPeerId < 0) return;
            NetWriter w = new NetWriter(PacketType.ResyncRequest, 8);
            w.WriteByte(Session.LocalPlayerId);
            SendToPeer(Session.HostPeerId, w.ToArray(), DeliveryMode.ReliableOrdered);
        }

        private void ConfigureClientSessionMeta(string status)
        {
            Session.Role = SessionRole.Client;
            Session.LocalPlayerId = ProtocolConstants.FirstClientPlayerId;
            Session.LocalPlayerName = OwnName("Goat");
            Session.Phase = ConnectionPhase.Connecting;
            Session.StatusMessage = status;
            ShowToast(status);
        }

        private SteamP2PTransport CreateSteamTransport()
        {
            SteamP2PTransport steam = new SteamP2PTransport(_log);
            steam.OnPeerConnected += HandlePeerConnected;
            steam.OnPeerDisconnected += HandlePeerDisconnected;
            steam.OnPacketReceived += HandlePacketReceived;
            steam.OnLobbyStatusChanged += (status, announce) =>
            {
                if (Session != null) Session.StatusMessage = status;
                if (announce) ShowToast(status);
            };
            _transport = steam;
            return steam;
        }

        // --mp-name first, then Steam, also for a connection that does not go through Steam.
        private string OwnName(string animal)
        {
            if (!string.IsNullOrEmpty(_options.PlayerName)) return _options.PlayerName;
            string steamName = IsSteamAvailable ? SteamFriends.GetPersonaName() : null;
            return string.IsNullOrWhiteSpace(steamName) ? animal : steamName;
        }

        public bool StartClient(string ip, int port)
        {
            Disconnect("Starting Client");
            CreateTransport();

            _options.LastJoinIp.Value = ip;
            if (!_transport.StartClient(ip, port))
            {
                Session.StatusMessage = $"Could not connect to {ip}:{port}";
                _log.Error(Session.StatusMessage);
                ShowToast(Session.StatusMessage);
                return false;
            }

            Session.Role = SessionRole.Client;
            Session.LocalPlayerId = ProtocolConstants.FirstClientPlayerId;
            Session.LocalPlayerName = OwnName("Goat");
            Session.Phase = ConnectionPhase.Connecting;
            Session.StatusMessage = $"Connecting to {ip}:{port}...";

            _log.Info($"Connecting Client to {ip}:{port}...");
            ShowToast($"Connecting to {ip}:{port}...");
            return true;
        }

        /// <summary>The player wants to stop playing together.</summary>
        public void Leave()
        {
            bool toMenu = Exit.InHostsCult;
            Disconnect("Offline");
            if (toMenu) Exit.Begin(null);
        }

        // The other side is gone.
        private void LoseHost(string reason)
        {
            bool toMenu = Exit.InHostsCult;
            string host = Session.GetPrimaryRemote()?.Name ?? "the host";
            Disconnect(reason);
            if (toMenu) Exit.Begin($"The connection to {host} ended.");
        }

        public void Disconnect(string reason = "Disconnected")
        {
            bool wasHost = Session?.IsHost == true;
            if (_transport != null)
            {
                _transport.OnPeerConnected -= HandlePeerConnected;
                _transport.OnPeerDisconnected -= HandlePeerDisconnected;
                _transport.OnPacketReceived -= HandlePacketReceived;
                _transport.Dispose();
                _transport = null;
            }

            Woolhaven.TakeBack();
            ResetSharedGameplay();
            _sessionGeneration++;
            _pendingAck = 0;
            _lastLocalPaused = _lastLocalLoading = false;
            if (wasHost || (Session.IsClient && Session.Phase == ConnectionPhase.InGame))
            {
                RemotePlayers?.DespawnRemoteOnDisconnect();
            }

            _snapshotAssembler.Reset();
            Pause?.Clear();
            WorldSync?.Reset();
            CrusadeSync?.Reset();
            CombatSync?.Reset();
            SplitLocationSync?.Reset();
            RemotePlayers?.Reset();
            Session?.Reset();
            if (Session != null)
            {
                Session.StatusMessage = reason;
            }
        }

        private void ResetSharedGameplay()
        {
            MenuClock.Clear();
            InteractionSync.Reset();
            CutsceneSync.Reset();
            DoorSync.Reset();
            WeaponSync.Reset();
            AdventureMap.Reset();
            SharedChoice.Reset();
            Arrival.Reset();
            Notes.Reset();
            Views.Reset();
            CultState.Reset();
            FollowerSync.Reset();
            StructureSync.Reset();
            EncounterSync.Reset();
            LootSync.Reset();
            StorySync.Reset();
        }

        private void ResyncSharedGameplay()
        {
            CultState.Resync();
            FollowerSync.Resync();
            StructureSync.Resync();
            InteractionSync.Resync();
            CutsceneSync.Resync();
            WeaponSync.Resync();
            DoorSync.Resync();
            EncounterSync.Resync();
            LootSync.Resync();
            StorySync.Resync();
            SharedChoice.Resync();
            Views.Resync();
        }

        private void CreateTransport()
        {
            LiteNetLibTransport udp = new LiteNetLibTransport();
            udp.OnPeerConnected += HandlePeerConnected;
            udp.OnPeerDisconnected += HandlePeerDisconnected;
            udp.OnPacketReceived += HandlePacketReceived;
            _transport = udp;
        }

        private void SendToPeer(int peerId, byte[] data, DeliveryMode mode)
        {
            _transport?.Send(peerId, data, data.Length, SessionPackets.Delivery(mode, data.Length));
        }

        internal FileLogger Log => _log;

        internal void SendFloorPlan(byte[] plan)
        {
            if (!Session.IsHost || !Session.HasRemotePlayers) return;
            var w = new NetWriter(PacketType.FloorPlan, plan.Length + 8);
            w.WriteBytes(plan);
            SendToHostOrBroadcast(w.ToArray(), DeliveryMode.ReliableOrdered);
        }

        private void SendToHostOrBroadcast(byte[] data, DeliveryMode mode)
        {
            if (_transport == null || !_transport.IsRunning) return;
            var partner = Session.GetPrimaryRemote();
            if (partner != null) SendToPeer(partner.PeerId, data, mode);
        }

        // A new cult gets its name only after a while.
        internal static string CultName(string unnamed) =>
            string.IsNullOrWhiteSpace(DataManager.Instance?.CultName) ? unnamed : DataManager.Instance.CultName;

        // The game drops a scene change that is asked for during another one, and with it the news that the host's world is
        // ready. So whoever joins during a loading screen hears from the host once it is over. The connection stays alive.
        private bool JoiningBehindLoadingScreen => Session.IsClient && MMTransition.IsPlaying && !_abandonedWorld &&
            Session.Phase != ConnectionPhase.LoadingWorld && Session.Phase != ConnectionPhase.InGame;

        // ---------------- UPDATE LOOP ----------------

        private void Update()
        {
            Application.runInBackground = true;
            MacFrameWatch.Frame();
            if (Session != null && Session.IsActive) HomeComing.Track(Session);

            // Register global Steam Friend Invite listener once Steam initializes.
            if (!_steamInviteRegistered && IsSteamAvailable)
            {
                _steamInviteRegistered = true;
                _steamLobbyInviteCb = Callback<GameLobbyJoinRequested_t>.Create(param =>
                {
                    _log.Info($"Steam Friend Invite accepted -> Lobby {param.m_steamIDLobby.m_SteamID}");
                    JoinSteamLobby(param.m_steamIDLobby);
                });
            }

            // Apply dual-instance side-by-side window placement once window is created, and again whenever the starting game changes its size.
            if (_options != null && _options.HasWindowRect && Time.unscaledTime - _bootTime > 1.0f && Time.unscaledTime - _bootTime < 40f &&
                Time.unscaledTime - _windowPlacedAt > 0.5f && (!_windowPlaced || !_options.HasWindowSize()))
            {
                _windowPlacedAt = Time.unscaledTime;
                _windowPlaced = true;
                _options.ApplyWindowPlacementIfRequested();
            }

            Exit.Tick();
            HandleAutoStart();
            if (!MMTransition.IsPlaying) _abandonedWorld = false;
            if (!JoiningBehindLoadingScreen) _transport?.Poll();
            if (Session.IsActive && _transport != null && !_transport.IsRunning)
            {
                LoseHost(Session.StatusMessage);
                return;
            }

            if (Session == null || !Session.IsActive)
            {
                return;
            }

            if (Session.IsHost && Session.Phase != ConnectionPhase.InGame && IsInPlayableWorld())
            {
                Session.Phase = ConnectionPhase.InGame;
                Session.StatusMessage = $"Hosting ({Session.RemotePlayers.Count + 1}/2)";
                _log.Info($"Host entered playable world '{SceneManager.GetActiveScene().name}'.");
            }

            float dt = Time.unscaledDeltaTime;
            UpdatePauseCoordination();
            RemotePlayers.Tick(dt);
            // MMTransition's scene callback can precede player placement and location initialization.
            if (Session.IsClient && _pendingAck != 0 && !MMTransition.IsPlaying &&
                RemotePlayers.LocalPlayer != null && PlayerFarming.Location != FollowerLocation.None)
            {
                SendSnapshotAck(_pendingAck, ok: true);
                CultState.EnterWorld();
                _pendingAck = 0;
                ShowToast($"You joined {CultName($"{Session.GetPrimaryRemote()?.Name ?? "your friend"}'s cult")}.");
            }
            WorldSync.ClientTickFollowerInterpolation(dt);
            if (Session.Phase == ConnectionPhase.InGame && Session.HasRemotePlayers)
            {
                InteractionSync.Tick();
                CutsceneSync.Tick();
                WeaponSync.Tick();
                DoorSync.Tick();
                AdventureMap.Tick();
                CultState.Tick();
                FollowerSync.Tick();
                StructureSync.Tick();
                EncounterSync.Tick();
                LootSync.Tick();
                StorySync.Tick();
                SharedChoice.Tick();
                Arrival.Tick();
                Broken.Tick();
                Notes.Tick();
                CarriedBody.Tick(RemotePlayers.RemotePlayer);
                Views.Tick();
            }
            CrusadeSync.Tick();
            CombatSync.ClientTickEnemyInterpolation(dt);
            SplitLocationSync.Tick();

            if (Session.Phase == ConnectionPhase.InGame)
            {
                // 25 Hz local player state sync
                _playerSyncTimer += dt;
                if (_playerSyncTimer >= 0.04f)
                {
                    _playerSyncTimer = 0f;
                    bool hasTarget = Session.IsClient || Session.HasRemotePlayers;
                    if (hasTarget && RemotePlayers.LocalPlayer != null && !MMTransition.IsPlaying)
                    {
                        bool inLocalMenu = UIMenuBase.ActiveMenus.Count > 0 || MMConversation.isPlaying;
                        PlayerStatePacket pkt = RemotePlayers.CaptureLocalState(++_playerStateSeq, inLocalMenu);
                        SendToHostOrBroadcast(pkt.Serialize(), DeliveryMode.UnreliableSequenced);
                    }
                }

                // 5 Hz per-player combat loadout / hearts / knockout sync
                _combatStateSyncTimer += dt;
                if (_combatStateSyncTimer >= 0.20f)
                {
                    _combatStateSyncTimer = 0f;
                    CombatSync.BroadcastLocalCombatState();
                }

                if (Session.IsHost && Session.HasRemotePlayers)
                {
                    // 5 Hz follower batch sync
                    _followerSyncTimer += dt;
                    if (_followerSyncTimer >= 0.20f)
                    {
                        _followerSyncTimer = 0f;
                        WorldSync.HostBroadcastFollowers();
                    }

                    // 1 Hz time/weather sync
                    _timeSyncTimer += dt;
                    if (_timeSyncTimer >= 1.0f)
                    {
                        _timeSyncTimer = 0f;
                        WorldSync.HostBroadcastTime();
                    }

                    // 20 Hz Host-authoritative enemy AI snapshot sync in Crusades
                    _enemySyncTimer += dt;
                    if (_enemySyncTimer >= 0.05f)
                    {
                        _enemySyncTimer = 0f;
                        CombatSync.HostBroadcastEnemies();
                    }
                }

                _telemetryTimer += dt;
                if (_telemetryTimer >= 5.0f)
                {
                    _telemetryTimer = 0f;
                    int pCount = PlayerFarming.players != null ? PlayerFarming.players.Count : 0;
                    int camCount = CameraFollowTarget.Instance != null ? CameraFollowTarget.Instance.targets.Count : -1;
                    PlayerFarming lp = RemotePlayers.LocalPlayer;
                    PlayerFarming rp = RemotePlayers.RemotePlayer;
                    string lpStr = lp != null ? $"{(lp.isLamb ? "Lamb" : "Goat")}@{lp.transform.position:F1}" : "none";
                    string rpStr = rp != null ? $"{(rp.isLamb ? "Lamb" : "Goat")}@{rp.transform.position:F1}" : "none";
                    string bgStr = MMBiomeGeneration.BiomeGenerator.Instance != null
                        ? $" Seed={MMBiomeGeneration.BiomeGenerator.Instance.Seed} Room=({MMBiomeGeneration.BiomeGenerator.Instance.CurrentX},{MMBiomeGeneration.BiomeGenerator.Instance.CurrentY}) Enemies={Health.team2?.Count ?? 0}"
                        : string.Empty;
                    _log.Info($"[SYNC] Role={Session.Role} Scene={SceneManager.GetActiveScene().name} Players={pCount} Local={lpStr} Remote={rpStr} CamTargets={camCount} TimeScale={Time.timeScale:F2} Ping={CurrentPingMs}ms RxStates={_remoteStatePacketsReceived}{bgStr}{DescribeHold(lp, rp)}");
                }
            }
        }

        // Whatever currently keeps the players from moving freely, for reports of someone being stuck.
        private string DescribeHold(PlayerFarming local, PlayerFarming remote)
        {
            var held = new List<string>();
            if (LetterBox.IsPlaying) held.Add("letterbox");
            if (MMConversation.isPlaying) held.Add(MMConversation.isBark ? "bark" : "dialogue");
            if (GameManager.overridePlayerPosition) held.Add("placing");
            if (CutsceneSync.IsPlaying) held.Add(CutsceneSync.IsMirroring ? "mirrored scene" : "shared scene");
            foreach (UIMenuBase menu in UIMenuBase.ActiveMenus) if (menu != null) held.Add(menu.GetType().Name);
            if (local != null && local.GoToAndStopping) held.Add("local walk");
            if (remote != null && remote.GoToAndStopping) held.Add("partner walk");
            if (local != null && local.IsKnockedOut) held.Add("local down");
            if (remote != null && remote.IsKnockedOut) held.Add("partner down");
            return held.Count == 0 ? string.Empty : " Held=" + string.Join("+", held);
        }

        private void LateUpdate()
        {
            _elsewhere?.LateTick();
            if (Session != null && Session.IsActive && Session.Phase == ConnectionPhase.InGame)
            {
                // Enforce non-blocking local menus & dual-pause policy:
                // Never allow a single player's local menu/pause to stall Time.timeScale when partner is active!
                if (!IsWorldFreezeAllowed && Time.timeScale == 0f)
                {
                    MenuClock.OnRestarted();
                    Time.timeScale = 1f;
                }
                else if (Session.WorldFrozenByPause && !MMTransition.IsPlaying && Time.timeScale != 0f)
                {
                    Time.timeScale = 0f;
                }
            }
            if (Session != null && Session.IsActive && Session.Phase == ConnectionPhase.InGame) UnlockViews.Tick();
            SharedSlowMotion.LateTick(this);
            Patches.CameraPatches.LateTick(this);
            HomeComing.WatchPartner();
        }

        private void HandleAutoStart()
        {
            if (_options == null || !_options.AutoStart) return;

            // Optional Host auto-load save slot (or in-memory QuickStart Base) from Main Menu for instant dual-instance testing.
            if (_options.AutoRole == SessionRole.Host && !_autoSaveLoadTriggered && (_options.AutoLoadSaveSlot >= 0 || _options.QuickStartBase))
            {
                if (SceneManager.GetActiveScene().name == "Main Menu" && Time.unscaledTime - _bootTime > 4.0f && !MMTransition.IsPlaying)
                {
                    _autoSaveLoadTriggered = true;
                    int slot = _options.AutoLoadSaveSlot;
                    if (slot >= 0 && SaveAndLoad.SaveExist(slot))
                    {
                        _log.Info($"Auto-loading Host save slot {slot} into Base Biome 1...");
                        SaveAndLoad.SAVE_SLOT = slot;
                        MMTransition.Play(MMTransition.TransitionType.ChangeRoomWaitToResume, MMTransition.Effect.BlackFade, "Base Biome 1", 1.5f, "", () =>
                        {
                            SaveAndLoad.Load(slot);
                        });
                    }
                    else if (_options.QuickStartBase)
                    {
                        _log.Info("Auto-starting in-memory QuickStart Base Biome 1 on Host...");
                        SaveAndLoad.SAVE_SLOT = 9;
                        DataManager.ResetData();
                        SaveSync.ProtectTemporaryCult(DataManager.Instance);
                        DataManager.Instance.QuickStartActive = true;
                        DataManager.Instance.OnboardingFinished = true;
                        DataManager.Instance.AllowSaving = false;
                        DataManager.Instance.DisableSaving = true;
                        SaveAndLoad.Loaded = true;
                        MMTransition.Play(MMTransition.TransitionType.ChangeRoomWaitToResume, MMTransition.Effect.BlackFade, "Base Biome 1", 1.5f, "", null);
                    }
                    else
                    {
                        _log.Warn($"Auto-load save slot {slot} does not exist; waiting for user to load a save on Host.");
                    }
                }
            }

            if (_options.AutoRole == SessionRole.Host)
            {
                if (!_autoActionDone && IsInPlayableWorld())
                {
                    _autoActionDone = true;
                    StartHost(_options.AutoPort);
                }
            }
            else if (_options.AutoRole == SessionRole.Client)
            {
                if (!Session.IsActive && Time.unscaledTime - _bootTime > 5.0f && Time.unscaledTime - _bootTime < 90.0f)
                {
                    if (!_autoActionDone || Time.unscaledTime - _lastClientRetryTime > 3.0f)
                    {
                        string scene = SceneManager.GetActiveScene().name;
                        if (scene == "Main Menu" || IsInPlayableWorld())
                        {
                            _autoActionDone = true;
                            _lastClientRetryTime = Time.unscaledTime;
                            StartClient(_options.AutoIp, _options.AutoPort);
                        }
                    }
                }
            }
        }

        private void UpdatePauseCoordination()
        {
            bool localPaused = IsPauseMenuOpen();
            bool localLoading = MMTransition.IsPlaying || SaveSync.PendingWorldLoad;

            if (localPaused == _lastLocalPaused && localLoading == _lastLocalLoading)
            {
                return;
            }

            _lastLocalPaused = localPaused;
            _lastLocalLoading = localLoading;

            if (Session.IsHost)
            {
                Pause.SetPlayerState(Session.LocalPlayerId, localPaused, localLoading);
                RecomputeAndBroadcastPause();
            }
            else if (Session.IsClient && Session.HostPeerId >= 0)
            {
                byte[] pkt = PacketBuilder.BuildPauseState(Session.LocalPlayerId, localPaused, localLoading);
                SendToPeer(Session.HostPeerId, pkt, DeliveryMode.ReliableOrdered);
            }
        }

        private void RecomputeAndBroadcastPause()
        {
            if (!Session.IsHost) return;
            Session.WorldFrozenByPause = Pause.ShouldFreezeWorld();
            Session.PausedMask = Pause.GetPausedMask();
            if (Session.HasRemotePlayers)
            {
                byte[] pkt = PacketBuilder.BuildPauseAuthority(Session.WorldFrozenByPause, Session.PausedMask);
                SendToHostOrBroadcast(pkt, DeliveryMode.ReliableOrdered);
            }
        }

        private static bool IsPauseMenuOpen()
        {
            for (int i = 0; i < UIMenuBase.ActiveMenus.Count; i++)
            {
                if (UIMenuBase.ActiveMenus[i] is UIPauseMenuController)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsInPlayableWorld()
        {
            string scene = SceneManager.GetActiveScene().name;
            return !string.IsNullOrEmpty(scene)
                && scene != "Main Menu"
                && scene != "BufferScene"
                && scene != "Splash"
                && DataManager.Instance != null
                && PlayerFarming.players != null
                && PlayerFarming.players.Count > 0;
        }

        private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            _log?.Info($"Scene loaded: {scene.name} (Role={Session?.Role}, Phase={Session?.Phase})");
            if (mode == LoadSceneMode.Single)
            {
                InteractionSync.LeaveScene();
                CutsceneSync.Reset();
                DoorSync.Reset();
                WeaponSync.Reset();
                AdventureMap.Reset();
                SharedChoice.LeaveScene();
                Arrival.LeaveScene();
                Views.LeaveScene();
                CombatSync.ClearRoomEnemyRegistry();
                CultState.LeaveScene();
                FollowerSync.LeaveScene();
                StructureSync.LeaveScene();
                EncounterSync.LeaveScene();
                LootSync.LeaveScene();
                StorySync.LeaveScene();
                RemotePlayers.Reset();
            }
            if (scene.name == "Main Menu" && Session.Phase == ConnectionPhase.InGame)
            {
                Disconnect("Returned to main menu");
                return;
            }
            if (mode == LoadSceneMode.Single && scene.name != "BufferScene" && Session.Phase == ConnectionPhase.InGame)
            {
                NetWriter w = new NetWriter(PacketType.SceneChangeNotice, 48);
                w.WriteByte(Session.LocalPlayerId);
                w.WriteInt32((int)PlayerFarming.Location);
                w.WriteString(scene.name);
                SendToHostOrBroadcast(w.ToArray(), DeliveryMode.ReliableOrdered);
            }
        }

        // ---------------- TRANSPORT EVENTS ----------------

        private void HandlePeerConnected(int peerId)
        {
            if (Session.IsHost)
            {
                _log.Info($"Peer {peerId} connected to Host; awaiting handshake.");
            }
            else if (Session.IsClient)
            {
                Session.HostPeerId = peerId;
                Session.Phase = ConnectionPhase.Handshaking;
                Session.StatusMessage = "Connecting...";
                _log.Info($"Connected to Host (peerId={peerId}); sending HandshakeRequest.");
                byte[] req = PacketBuilder.BuildHandshakeRequest(Plugin.PluginVersion, Session.LocalPlayerName, GameManager.AuthenticateMajorDLC());
                SendToPeer(peerId, req, DeliveryMode.ReliableOrdered);
            }
        }

        private void HandlePeerDisconnected(int peerId, string reason)
        {
            _log.Warn($"Peer {peerId} disconnected: {reason}");
            if (Session.IsHost)
            {
                if (Session.RemoveByPeer(peerId, out RemotePlayerInfo removed))
                {
                    Pause.UnregisterPlayer(removed.PlayerId);
                    Woolhaven.TakeBack();
                    ResetSharedGameplay();
                    _pendingAck = 0;
                    CrusadeSync.Reset();
                    CombatSync.Reset();
                    RecomputeAndBroadcastPause();
                    RemotePlayers.DespawnRemoteOnDisconnect();
                    ShowToast($"{removed.Name} left.");
                    Session.StatusMessage = "Hosting (1/2)";
                }
            }
            else if (Session.IsClient)
            {
                bool joined = Session.Phase == ConnectionPhase.InGame || Session.Phase == ConnectionPhase.LoadingWorld;
                string text = joined ? "The connection to the host ended." : "Nobody answered. Check the address, and that your friend is hosting.";
                LoseHost(text);
                ShowToast(text, 6f);
            }
        }

        private void HandlePacketReceived(int peerId, byte[] data, int length)
        {
            try
            {
                NetReader r = new NetReader(data, length);
                PacketType type = r.ReadPacketType();
                if (!SessionPackets.Accept(Session, peerId, type)) return;

                switch (type)
                {
                    case PacketType.HandshakeRequest:
                        HostHandleHandshakeRequest(peerId, r);
                        break;
                    case PacketType.HandshakeAccept:
                        ClientHandleHandshakeAccept(peerId, r);
                        break;
                    case PacketType.HandshakeReject:
                        string rejectReason = r.ReadString();
                        ShowToast($"Could not join: {rejectReason}");
                        Disconnect($"Rejected: {rejectReason}");
                        break;
                    case PacketType.SaveSnapshotBegin:
                        ClientHandleSnapshotBegin(r);
                        break;
                    case PacketType.SaveSnapshotChunk:
                        ClientHandleSnapshotChunk(r);
                        break;
                    case PacketType.SaveSnapshotAck:
                        HostHandleSnapshotAck(peerId, r);
                        break;
                    case PacketType.PlayerState:
                        HandlePlayerState(peerId, r);
                        break;
                    case PacketType.PauseState:
                        HostHandlePauseState(r);
                        break;
                    case PacketType.PauseAuthority:
                        ClientHandlePauseAuthority(r);
                        break;
                    case PacketType.TimeSync:
                        WorldSync.ClientApplyTime(r);
                        break;
                    case PacketType.InventorySync:
                        WorldSync.ClientApplyInventorySync(r);
                        break;
                    case PacketType.InventoryDeltaRequest:
                        WorldSync.HostHandleInventoryDeltaRequest(peerId, r);
                        break;
                    case PacketType.StructureBuilt:
                        StructureSync.ClientApplyStructureBuilt(r);
                        break;
                    case PacketType.StructureRemoved:
                        StructureSync.ClientApplyStructureRemoved(r);
                        break;
                    case PacketType.StructureBuildRequest:
                        StructureSync.HostHandleStructureBuildRequest(peerId, r);
                        break;
                    case PacketType.StructureRemoveRequest:
                        StructureSync.HostHandleStructureRemoveRequest(peerId, r);
                        break;
                    case PacketType.FollowerBatchSync:
                        WorldSync.ClientApplyFollowerBatch(r);
                        break;
                    case PacketType.InteractionFocus:
                        InteractionSync.Handle(r);
                        break;
                    case PacketType.CutsceneSync:
                        CutsceneSync.Handle(r);
                        break;
                    case PacketType.WeaponSync:
                        WeaponSync.Handle(r);
                        break;
                    case PacketType.DoorSync:
                        DoorSync.Handle(r);
                        break;
                    case PacketType.AdventureMapChoice:
                        AdventureMap.Handle(r);
                        break;
                    case PacketType.CultNote:
                        Notes.Handle(r);
                        break;
                    case PacketType.GoatArrival:
                        Arrival.Handle(r);
                        break;
                    case PacketType.PartnerView:
                        Views.Handle(r);
                        break;
                    case PacketType.SharedChoice:
                        SharedChoice.Handle(r);
                        break;
                    case PacketType.CultState:
                        CultState.Handle(r);
                        break;
                    case PacketType.FollowerSync:
                        FollowerSync.Handle(r);
                        break;
                    case PacketType.EncounterSync:
                        EncounterSync.Handle(r);
                        break;
                    case PacketType.LootSync:
                        LootSync.Handle(r);
                        break;
                    case PacketType.StorySync:
                        StorySync.Handle(r);
                        break;
                    case PacketType.SceneChangeNotice:
                        HandleSceneChangeNotice(r);
                        break;
                    case PacketType.ToastMessage:
                        ShowToast(r.ReadString());
                        break;
                    case PacketType.CrusadeProposal:
                        CrusadeSync.HandleCrusadeProposal(peerId, r);
                        break;
                    case PacketType.CrusadeProposalResponse:
                        CrusadeSync.HandleCrusadeProposalResponse(peerId, r);
                        break;
                    case PacketType.CrusadeStart:
                        CrusadeSync.HandleCrusadeStart(r);
                        break;
                    case PacketType.RoomTransitionReady:
                        CrusadeSync.HostHandleRoomReady(r);
                        break;
                    case PacketType.RoomTransitionWait:
                        CrusadeSync.ClientHandleRoomWait(r);
                        break;
                    case PacketType.FloorPlan:
                        FloorPlan.Receive(r.ReadBytes());
                        break;
                    case PacketType.RoomTransitionCommit:
                        CrusadeSync.ClientHandleRoomCommit(r);
                        break;
                    case PacketType.EnemyBatchSync:
                        CombatSync.ClientApplyEnemyBatch(r);
                        break;
                    case PacketType.EnemyHitClaim:
                        CombatSync.HostHandleEnemyHitClaim(peerId, r);
                        break;
                    case PacketType.EnemyHealthEvent:
                        CombatSync.ClientHandleEnemyHealthEvent(r);
                        break;
                    case PacketType.ProjectileSpawn:
                        CombatSync.ClientHandleProjectileSpawn(r);
                        break;
                    case PacketType.PlayerCombatState:
                        CombatSync.ApplyRemoteCombatState(r);
                        break;
                    case PacketType.PlayerKnockoutEvent:
                        CombatSync.HandlePlayerKnockoutEvent(r);
                        break;
                    case PacketType.PlayerReviveRequest:
                        CombatSync.HostHandleReviveRequest(r);
                        break;
                    case PacketType.PlayerReviveCommit:
                        CombatSync.HandleReviveCommit(r);
                        break;
                    case PacketType.TempleCeremonyProposal:
                        SplitLocationSync.HandleTempleProposal(r);
                        break;
                    case PacketType.TempleCeremonyResponse:
                        SplitLocationSync.HandleTempleResponse(r);
                        break;
                    case PacketType.TempleCeremonySync:
                        SplitLocationSync.HandleCeremony(r);
                        break;
                    case PacketType.ResyncRequest:
                        HostHandleResyncRequest(peerId);
                        break;
                    case PacketType.CrusadeDropInInfo:
                        CrusadeSync.ClientHandleCrusadeDropInInfo(r);
                        break;
                }
            }
            catch (Exception ex)
            {
                _log.Error($"Error handling packet from peer {peerId}: {ex}");
            }
        }

        // ---------------- HANDSHAKE & SNAPSHOT ----------------

        private void HostHandleHandshakeRequest(int peerId, NetReader r)
        {
            if (!Session.IsHost) return;

            int protoVersion = r.ReadInt32();
            string modVersion = r.ReadString();
            string playerName = r.ReadString();

            if (protoVersion != ProtocolConstants.ProtocolVersion)
            {
                SendToPeer(peerId, PacketBuilder.BuildHandshakeReject("you both need the same mod version."), DeliveryMode.ReliableOrdered);
                return;
            }

            if (!IsInPlayableWorld())
            {
                SendToPeer(peerId, PacketBuilder.BuildHandshakeReject("the host has not loaded a save yet."), DeliveryMode.ReliableOrdered);
                return;
            }

            // Before anything of the cult is sent. The game of somebody without the DLC would switch it off in what it receives.
            bool ownsWoolhaven = r.ReadBool();
            if (!ownsWoolhaven && Woolhaven.HasBegun)
            {
                string who = string.IsNullOrEmpty(playerName) ? "Your friend" : playerName;
                _log.Info($"Refused '{who}' (peer={peerId}): this cult plays Woolhaven, which they do not own.");
                ShowToast($"{who} can't join: your cult has started the Woolhaven DLC, and they don't own it.", 8f);
                SendToPeer(peerId, PacketBuilder.BuildHandshakeReject("this cult has started the Woolhaven DLC, which you don't own."), DeliveryMode.ReliableOrdered);
                return;
            }

            bool inCrusade = LocationManager.LocationIsDungeon(PlayerFarming.Location);
            string sceneName = SceneManager.GetActiveScene().name;

            byte assignedId = ProtocolConstants.FirstClientPlayerId;
            RemotePlayerInfo info = new RemotePlayerInfo
            {
                PlayerId = assignedId,
                PeerId = peerId,
                Name = string.IsNullOrEmpty(playerName) ? "Goat" : playerName,
                OwnsWoolhaven = ownsWoolhaven,
                IsLamb = false,
                Location = (int)PlayerFarming.Location,
                SceneName = sceneName
            };
            Session.AddOrUpdateRemote(info);
            if (Woolhaven.PutAside()) ShowToast($"{info.Name} doesn't own Woolhaven, so it stays closed while you play together.", 8f);
            Pause.RegisterPlayer(assignedId);
            RecomputeAndBroadcastPause();

            _log.Info($"Accepted Client '{info.Name}' (peer={peerId}, playerId={assignedId}, mod={modVersion}, inCrusade={inCrusade}); sending DataManager snapshot for scene '{sceneName}'.");
            SendToPeer(peerId, PacketBuilder.BuildHandshakeAccept(assignedId, (int)PlayerFarming.Location, sceneName, inCrusade, Session.LocalPlayerName), DeliveryMode.ReliableOrdered);

            // M5 Mid-Crusade drop-in: send live dungeon seed & current room so Client lands right beside Host!
            if (inCrusade && BiomeGenerator.Instance != null)
            {
                NetWriter drop = new NetWriter(PacketType.CrusadeDropInInfo, 64);
                drop.WriteInt32((int)BiomeGenerator.Instance.DungeonLocation);
                drop.WriteString(sceneName);
                drop.WriteInt32(CrusadeSync.FloorSeed);
                drop.WriteInt32(GameManager.CurrentDungeonLayer);
                drop.WriteBool(GameManager.DungeonUseAllLayers);
                drop.WriteBool(DataManager.Instance != null && DataManager.Instance.DungeonBossFight);
                drop.WriteInt32(BiomeGenerator.Instance.CurrentX);
                drop.WriteInt32(BiomeGenerator.Instance.CurrentY);
                drop.WriteInt32(GameManager.CurrentDungeonFloor);
                RoomLayout.WriteHistory(drop);
                RunMap.Write(drop);
                drop.WriteInt32(BiomeGenerator.Instance.Seed);
                drop.WriteBytes(FloorPlan.Current);
                SendToPeer(peerId, drop.ToArray(), DeliveryMode.ReliableOrdered);
                _log.Info($"Sent CrusadeDropInInfo: Seed={BiomeGenerator.Instance.Seed}, Room=({BiomeGenerator.Instance.CurrentX},{BiomeGenerator.Instance.CurrentY}).");
            }
            byte[] rawSave = SaveSync.CaptureHostDataManagerBytes();
            int transferId = _nextTransferId++;
            _pendingAck = transferId;
            Arrival.Expect();
            Broken.Forget();
            SnapshotSplitResult split = SnapshotChunker.Split(transferId, rawSave, ProtocolConstants.SnapshotChunkSize);

            NetWriter begin = new NetWriter(PacketType.SaveSnapshotBegin, 64);
            begin.WriteInt32(split.TransferId);
            begin.WriteInt32(split.CompressedLength);
            begin.WriteInt32(split.Chunks.Count);
            begin.WriteInt32(split.UncompressedLength);
            begin.WriteUInt32(split.Crc32);
            begin.WriteInt32((int)PlayerFarming.Location);
            begin.WriteString(sceneName);
            SendToPeer(peerId, begin.ToArray(), DeliveryMode.ReliableOrdered);

            for (int i = 0; i < split.Chunks.Count; i++)
            {
                NetWriter chunkPkt = new NetWriter(PacketType.SaveSnapshotChunk, split.Chunks[i].Data.Length + 16);
                chunkPkt.WriteInt32(split.TransferId);
                chunkPkt.WriteInt32(split.Chunks[i].ChunkIndex);
                chunkPkt.WriteBytes(split.Chunks[i].Data);
                SendToPeer(peerId, chunkPkt.ToArray(), DeliveryMode.ReliableOrdered);
            }

            _log.Info($"Queued snapshot transfer #{transferId}: {split.UncompressedLength} raw -> {split.CompressedLength} gzip bytes across {split.Chunks.Count} chunks.");
            Session.StatusMessage = $"{info.Name} is joining...";
        }

        private void ClientHandleHandshakeAccept(int peerId, NetReader r)
        {
            byte assignedId = r.ReadByte();
            int hostLocation = r.ReadInt32();
            string sceneName = r.ReadString();
            bool hostInCrusade = r.ReadBool();
            _ = hostInCrusade;

            Session.LocalPlayerId = assignedId;
            Session.Phase = ConnectionPhase.TransferringSnapshot;
            Session.StatusMessage = "Loading the cult...";

            Session.AddOrUpdateRemote(new RemotePlayerInfo
            {
                PlayerId = ProtocolConstants.HostPlayerId,
                PeerId = peerId,
                Name = r.ReadString(),
                IsLamb = true,
                Location = hostLocation,
                SceneName = sceneName
            });
            _log.Info($"Handshake accepted! Assigned playerId={assignedId}, Host scene='{sceneName}', loc={(FollowerLocation)hostLocation}.");
        }

        private int _pendingSnapshotLocation;
        private string _pendingSnapshotScene;

        private void ClientHandleSnapshotBegin(NetReader r)
        {
            int transferId = r.ReadInt32();
            int compressedLen = r.ReadInt32();
            int totalChunks = r.ReadInt32();
            int uncompressedLen = r.ReadInt32();
            uint crc32 = r.ReadUInt32();
            _pendingSnapshotLocation = r.ReadInt32();
            _pendingSnapshotScene = r.ReadString();

            _snapshotAssembler.Begin(transferId, compressedLen, totalChunks, crc32);
            Session.Phase = ConnectionPhase.TransferringSnapshot;
            Session.StatusMessage = "Loading the cult...";
            _log.Info($"Receiving snapshot #{transferId}: {compressedLen} compressed ({uncompressedLen} raw) across {totalChunks} chunks.");
        }

        private void ClientHandleSnapshotChunk(NetReader r)
        {
            int transferId = r.ReadInt32();
            int chunkIndex = r.ReadInt32();
            byte[] chunkBytes = r.ReadBytes();

            bool complete = _snapshotAssembler.AddChunk(transferId, chunkIndex, chunkBytes, out byte[] rawDecompressed, out string error);
            if (!string.IsNullOrEmpty(error))
            {
                _log.Error($"Snapshot chunk error: {error}");
                SendSnapshotAck(transferId, ok: false);
                ShowToast("Joining failed. Please try again.");
                Disconnect("Invalid save snapshot");
                return;
            }

            if (!complete)
            {
                Session.StatusMessage = $"Loading the cult... {SnapshotProgressPercent}%";
                return;
            }

            Session.Phase = ConnectionPhase.LoadingWorld;
            Session.StatusMessage = "Loading the cult...";
            _log.Info($"Snapshot #{transferId} complete ({rawDecompressed.Length} bytes). Loading world...");
            int generation = _sessionGeneration;
            if (_abandonedWorld && MMTransition.IsPlaying)
            {
                _log.Info("Leaving the unfinished world of the previous connection.");
                MMTransition.StopCurrentTransition();
            }
            _abandonedWorld = false;

            bool started = SaveSync.ApplyClientDataManagerSnapshot(
                rawDecompressed,
                (FollowerLocation)_pendingSnapshotLocation,
                _pendingSnapshotScene,
                onSceneReady: () =>
                {
                    if (generation != _sessionGeneration || !Session.IsClient)
                    {
                        _abandonedWorld = true;
                        return;
                    }
                    Session.Phase = ConnectionPhase.InGame;
                    Session.StatusMessage = "Connected";
                    _pendingAck = transferId;
                    Arrival.Expect();
                });

            if (!started)
            {
                SendSnapshotAck(transferId, ok: false);
                Disconnect("Failed to load save snapshot");
            }
        }

        private void SendSnapshotAck(int transferId, bool ok)
        {
            NetWriter w = new NetWriter(PacketType.SaveSnapshotAck, 12);
            w.WriteInt32(transferId);
            w.WriteBool(ok);
            SendToPeer(Session.HostPeerId, w.ToArray(), DeliveryMode.ReliableOrdered);
        }

        private void HostHandleSnapshotAck(int peerId, NetReader r)
        {
            int transferId = r.ReadInt32();
            bool ok = r.ReadBool();
            if (!Session.IsHost || _pendingAck == 0 || transferId != _pendingAck) return;
            _pendingAck = 0;

            if (ok)
            {
                string name = Session.TryGetRemoteByPeer(peerId, out RemotePlayerInfo info) ? info.Name : "Goat";
                _log.Info($"Client '{name}' finished loading snapshot #{transferId}! Session live.");
                Session.StatusMessage = "Hosting (2/2)";
                ShowToast($"{name} joined {CultName("your cult")}.");
                RecomputeAndBroadcastPause();
                WorldSync.HostBroadcastInventorySnapshot(peerId);
                ResyncSharedGameplay();
                WorldSync.HostBroadcastTime();
                if (_options != null && _options.TestCrusadeAutoEnter)
                {
                    _log.Info("--mp-test-crusade active: launching synchronized Darkwood Crusade (Dungeon1)...");
                    CrusadeSync.HostLaunchAuthorizedCrusade(FollowerLocation.Dungeon1_1, "Dungeon1");
                }
            }
            else
            {
                _log.Warn($"Client reported snapshot #{transferId} failure.");
            }
        }

        // ---------------- LIVE STATE HANDLERS ----------------

        private void HandlePlayerState(int peerId, NetReader r)
        {
            PlayerStatePacket pkt = PlayerStatePacket.Deserialize(r);
            if (Session.Phase != ConnectionPhase.InGame ||
                !Session.TryGetRemoteByPeer(peerId, out RemotePlayerInfo info) || info.PlayerId != pkt.PlayerId ||
                (info.HasState && unchecked((int)(pkt.Sequence - info.LastState.Sequence)) <= 0)) return;

            _remoteStatePacketsReceived++;
            info.Location = pkt.Location;
            info.IsInLocalMenu = pkt.IsInLocalMenu;
            info.LastState = pkt;
            info.HasState = true;
            info.LastStateReceivedAt = Time.unscaledTime;
            if (!MMTransition.IsPlaying)
            {
                RemotePlayers.ApplyRemoteState(pkt);
            }
        }

        private void HostHandlePauseState(NetReader r)
        {
            if (!Session.IsHost) return;
            byte playerId = r.ReadByte();
            bool isPaused = r.ReadBool();
            bool isLoading = r.ReadBool();
            Pause.SetPlayerState(playerId, isPaused, isLoading);
            if (Session.TryGetRemoteById(playerId, out RemotePlayerInfo info))
            {
                info.IsPaused = isPaused;
            }
            RecomputeAndBroadcastPause();
        }

        private void ClientHandlePauseAuthority(NetReader r)
        {
            Session.WorldFrozenByPause = r.ReadBool();
            Session.PausedMask = r.ReadByte();
        }

        private void HandleSceneChangeNotice(NetReader r)
        {
            byte playerId = r.ReadByte();
            int location = r.ReadInt32();
            string sceneName = r.ReadString();
            if (Session.TryGetRemoteById(playerId, out RemotePlayerInfo info))
            {
                info.Location = location;
                info.SceneName = sceneName;
                _log.Info($"Partner '{info.Name}' changed scene to '{sceneName}' ({(FollowerLocation)location}).");
            }
        }

        private void HostHandleResyncRequest(int peerId)
        {
            if (!Session.IsHost) return;
            _log.Info($"Fulfilling manual resync request for peer {peerId}.");
            WorldSync.HostBroadcastInventorySnapshot(peerId);
            ResyncSharedGameplay();
            WorldSync.HostBroadcastTime();
            WorldSync.HostBroadcastFollowers();
            SendToPeer(peerId, PacketBuilder.BuildToast("Up to date."), DeliveryMode.ReliableOrdered);
        }
    }
}
