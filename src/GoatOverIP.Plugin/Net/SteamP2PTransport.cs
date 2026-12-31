using System;
using System.Collections.Generic;
using GoatOverIP.Core.Net;
using GoatOverIP.Plugin.Runtime;
using Steamworks;

namespace GoatOverIP.Plugin.Net
{
    /// <summary>
    /// Valve Steam P2P transport over SteamMatchmaking lobbies + SteamNetworking (SDR relay enabled).
    /// Zero port forwarding required; works across NATs and supports Steam Friend Invites + Lobby Codes.
    /// </summary>
    public sealed class SteamP2PTransport : INetworkTransport
    {
        private const int Channel = 0;
        private const int MaxPacketBufferBytes = 128 * 1024;

        private readonly FileLogger _log;
        private readonly byte[] _recvBuffer = new byte[MaxPacketBufferBytes];

        private readonly Dictionary<int, CSteamID> _peerIdToSteam = new Dictionary<int, CSteamID>();
        private readonly Dictionary<ulong, int> _steamToPeerId = new Dictionary<ulong, int>();
        private int _nextPeerId = 1;
        private long _lastPing;
        private int _pingMs = -1;

        private bool _isRunning;
        private bool _isHost;
        private CSteamID _currentLobbyId = CSteamID.Nil;
        private CSteamID _hostSteamId = CSteamID.Nil;

        private CallResult<LobbyCreated_t> _lobbyCreatedCall;
        private CallResult<LobbyEnter_t> _lobbyEnterCall;
        private Callback<LobbyChatUpdate_t> _lobbyChatUpdateCb;
        private Callback<P2PSessionRequest_t> _p2pSessionRequestCb;
        private Callback<P2PSessionConnectFail_t> _p2pConnectFailCb;

        public bool IsRunning => _isRunning;
        public bool IsHost => _isHost;
        public int ConnectedPeerCount => _peerIdToSteam.Count;

        public CSteamID CurrentLobbyId => _currentLobbyId;
        public string LobbyCode => _currentLobbyId.IsValid() ? _currentLobbyId.m_SteamID.ToString() : string.Empty;

        public event Action<int> OnPeerConnected;
        public event Action<int, string> OnPeerDisconnected;
        public event Action<int, byte[], int> OnPacketReceived;
        /// <summary>The text, and whether it is news to a player who is not looking at the online page.</summary>
        public event Action<string, bool> OnLobbyStatusChanged;

        public SteamP2PTransport(FileLogger log)
        {
            _log = log;
        }

        public static bool IsSteamReady()
        {
            try
            {
                return SteamManager.Initialized;
            }
            catch
            {
                return false;
            }
        }

        public bool StartHost(int port, int maxClients = 1)
        {
            _ = port;
            if (!IsSteamReady())
            {
                _log.Error("SteamP2PTransport: Steam is not initialized.");
                return false;
            }

            Stop();
            _isHost = true;
            _isRunning = true;
            SteamNetworking.AllowP2PPacketRelay(true);
            RegisterCallbacks();

            SteamAPICall_t handle = SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypeFriendsOnly, Math.Max(2, maxClients + 1));
            _lobbyCreatedCall.Set(handle);
            OnLobbyStatusChanged?.Invoke("Creating lobby...", false);
            _log.Info("SteamP2PTransport: Creating Friends-Only Steam Lobby...");
            return true;
        }

        public bool StartClient(string lobbyCode, int port = 0)
        {
            _ = port;
            if (!IsSteamReady())
            {
                _log.Error("SteamP2PTransport: Steam is not initialized.");
                return false;
            }

            if (!ulong.TryParse((lobbyCode ?? string.Empty).Trim(), out ulong rawId) || rawId == 0)
            {
                _log.Error($"SteamP2PTransport: Invalid Steam Lobby Code '{lobbyCode}'.");
                return false;
            }

            return JoinLobby(new CSteamID(rawId));
        }

        public bool JoinLobby(CSteamID lobbyId)
        {
            if (!IsSteamReady() || !lobbyId.IsValid())
            {
                return false;
            }

            Stop();
            _isHost = false;
            _isRunning = true;
            SteamNetworking.AllowP2PPacketRelay(true);
            RegisterCallbacks();

            SteamAPICall_t handle = SteamMatchmaking.JoinLobby(lobbyId);
            _lobbyEnterCall.Set(handle);
            OnLobbyStatusChanged?.Invoke("Joining lobby...", true);
            _log.Info($"SteamP2PTransport: Joining Steam Lobby {lobbyId.m_SteamID}...");
            return true;
        }

        public void OpenInviteOverlay()
        {
            if (IsSteamReady() && _currentLobbyId.IsValid())
            {
                SteamFriends.ActivateGameOverlayInviteDialog(_currentLobbyId);
            }
        }

        public void Stop()
        {
            if (_isRunning && IsSteamReady())
            {
                foreach (CSteamID remote in _peerIdToSteam.Values)
                {
                    try { SteamNetworking.CloseP2PSessionWithUser(remote); } catch { }
                }

                if (_currentLobbyId.IsValid())
                {
                    try { SteamMatchmaking.LeaveLobby(_currentLobbyId); } catch { }
                }
            }

            UnregisterCallbacks();
            _peerIdToSteam.Clear();
            _steamToPeerId.Clear();
            _lastPing = 0;
            _pingMs = -1;
            _currentLobbyId = CSteamID.Nil;
            _hostSteamId = CSteamID.Nil;
            _isRunning = false;
            _isHost = false;
        }

        public void Poll()
        {
            if (!_isRunning || !IsSteamReady()) return;

            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_peerIdToSteam.Count != 0 && now - _lastPing >= 2 * System.Diagnostics.Stopwatch.Frequency)
            {
                _lastPing = now;
                var ping = new NetWriter(PacketType.Ping, 9);
                ping.WriteInt64(now);
                Broadcast(ping.ToArray(), ping.Length, DeliveryMode.UnreliableSequenced);
            }
            while (_isRunning && SteamNetworking.IsP2PPacketAvailable(out uint msgSize, Channel))
            {
                if (msgSize == 0 || msgSize > MaxPacketBufferBytes)
                {
                    // Drain oversized/empty packet cleanly.
                    byte[] scratch = new byte[Math.Max(1u, Math.Min(msgSize, 1024u * 1024u))];
                    if (!SteamNetworking.ReadP2PPacket(scratch, (uint)scratch.Length, out _, out _, Channel)) break;
                    continue;
                }

                if (!SteamNetworking.ReadP2PPacket(_recvBuffer, (uint)_recvBuffer.Length, out uint bytesRead, out CSteamID sender, Channel)) break;
                if (!_steamToPeerId.TryGetValue(sender.m_SteamID, out int peerId)) continue;
                if (bytesRead == 9 && _recvBuffer[0] == (byte)PacketType.Ping)
                {
                    _recvBuffer[0] = (byte)PacketType.Pong;
                    Send(peerId, _recvBuffer, 9, DeliveryMode.UnreliableSequenced);
                }
                else if (bytesRead == 9 && _recvBuffer[0] == (byte)PacketType.Pong)
                {
                    if (BitConverter.ToInt64(_recvBuffer, 1) == _lastPing)
                        _pingMs = (int)((now - _lastPing) * 1000 / System.Diagnostics.Stopwatch.Frequency);
                }
                else
                {
                    // The runtime decodes synchronously during this callback.
                    OnPacketReceived?.Invoke(peerId, _recvBuffer, (int)bytesRead);
                }
            }
        }

        public void Send(int peerId, byte[] data, int length, DeliveryMode mode)
        {
            if (!_isRunning || !IsSteamReady() || data == null || length <= 0) return;

            if (_peerIdToSteam.TryGetValue(peerId, out CSteamID target))
            {
                if (!SteamNetworking.SendP2PPacket(target, data, (uint)length, ToSteamSend(mode), Channel))
                    _log.Warn($"Steam could not enqueue {(PacketType)data[0]} ({length} bytes)");
            }
        }

        public void Broadcast(byte[] data, int length, DeliveryMode mode, int excludePeerId = -1)
        {
            if (!_isRunning || !IsSteamReady() || data == null || length <= 0) return;

            EP2PSend sendType = ToSteamSend(mode);
            foreach (KeyValuePair<int, CSteamID> kvp in _peerIdToSteam)
            {
                if (kvp.Key == excludePeerId) continue;
                SteamNetworking.SendP2PPacket(kvp.Value, data, (uint)length, sendType, Channel);
            }
        }

        public int GetPingMs(int peerId)
        {
            return _isRunning && _peerIdToSteam.Count > 0 ? _pingMs : -1;
        }

        private void RegisterCallbacks()
        {
            UnregisterCallbacks();
            _lobbyCreatedCall = CallResult<LobbyCreated_t>.Create(OnLobbyCreated);
            _lobbyEnterCall = CallResult<LobbyEnter_t>.Create(OnLobbyEntered);
            _lobbyChatUpdateCb = Callback<LobbyChatUpdate_t>.Create(OnLobbyChatUpdate);
            _p2pSessionRequestCb = Callback<P2PSessionRequest_t>.Create(OnP2PSessionRequest);
            _p2pConnectFailCb = Callback<P2PSessionConnectFail_t>.Create(OnP2PSessionConnectFail);
        }

        private void UnregisterCallbacks()
        {
            _lobbyCreatedCall?.Dispose();
            _lobbyCreatedCall = null;
            _lobbyEnterCall?.Dispose();
            _lobbyEnterCall = null;
            _lobbyChatUpdateCb?.Dispose();
            _lobbyChatUpdateCb = null;
            _p2pSessionRequestCb?.Dispose();
            _p2pSessionRequestCb = null;
            _p2pConnectFailCb?.Dispose();
            _p2pConnectFailCb = null;
        }

        private void OnLobbyCreated(LobbyCreated_t param, bool ioFailure)
        {
            if (ioFailure || param.m_eResult != EResult.k_EResultOK)
            {
                _log.Error($"SteamP2PTransport: CreateLobby failed ({param.m_eResult}, ioFailure={ioFailure}).");
                OnLobbyStatusChanged?.Invoke("Steam could not create a lobby.", true);
                Stop();
                return;
            }

            _currentLobbyId = new CSteamID(param.m_ulSteamIDLobby);
            _hostSteamId = SteamUser.GetSteamID();
            SteamMatchmaking.SetLobbyData(_currentLobbyId, "goip_proto", ProtocolConstants.ProtocolVersion.ToString());
            SteamMatchmaking.SetLobbyData(_currentLobbyId, "goip_host", SteamFriends.GetPersonaName());
            SteamMatchmaking.SetLobbyJoinable(_currentLobbyId, true);

            _log.Info($"SteamP2PTransport: Lobby created! Code={LobbyCode}");
            OnLobbyStatusChanged?.Invoke("Lobby open.", false);
        }

        private void OnLobbyEntered(LobbyEnter_t param, bool ioFailure)
        {
            if (ioFailure || param.m_EChatRoomEnterResponse != (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
            {
                _log.Error($"SteamP2PTransport: JoinLobby failed (response={param.m_EChatRoomEnterResponse}, ioFailure={ioFailure}).");
                OnLobbyStatusChanged?.Invoke("Could not join the lobby.", true);
                Stop();
                return;
            }

            _currentLobbyId = new CSteamID(param.m_ulSteamIDLobby);
            _hostSteamId = SteamMatchmaking.GetLobbyOwner(_currentLobbyId);
            if (_hostSteamId == SteamUser.GetSteamID() ||
                SteamMatchmaking.GetLobbyData(_currentLobbyId, "goip_proto") != ProtocolConstants.ProtocolVersion.ToString())
            {
                OnLobbyStatusChanged?.Invoke("The lobby is gone, or uses another mod version.", true);
                Stop();
                return;
            }

            int hostPeerId = EnsurePeerRegistered(_hostSteamId);
            _log.Info($"SteamP2PTransport: Entered lobby {LobbyCode}, host SteamID={_hostSteamId.m_SteamID} (peerId={hostPeerId}).");
            OnLobbyStatusChanged?.Invoke("Joined the lobby.", false);
            OnPeerConnected?.Invoke(hostPeerId);
        }

        private void OnLobbyChatUpdate(LobbyChatUpdate_t param)
        {
            if (!_currentLobbyId.IsValid() || param.m_ulSteamIDLobby != _currentLobbyId.m_SteamID) return;

            CSteamID changedUser = new CSteamID(param.m_ulSteamIDUserChanged);
            if (changedUser == SteamUser.GetSteamID()) return;

            EChatMemberStateChange change = (EChatMemberStateChange)param.m_rgfChatMemberStateChange;
            if (_isHost && (change & EChatMemberStateChange.k_EChatMemberStateChangeEntered) != 0)
            {
                int peerId = EnsurePeerRegistered(changedUser);
                _log.Info($"SteamP2PTransport: Steam user {changedUser.m_SteamID} entered lobby (peerId={peerId}).");
                OnPeerConnected?.Invoke(peerId);
            }
            else if ((change & (EChatMemberStateChange.k_EChatMemberStateChangeLeft
                | EChatMemberStateChange.k_EChatMemberStateChangeDisconnected
                | EChatMemberStateChange.k_EChatMemberStateChangeKicked
                | EChatMemberStateChange.k_EChatMemberStateChangeBanned)) != 0)
            {
                if (_steamToPeerId.TryGetValue(changedUser.m_SteamID, out int peerId))
                {
                    _steamToPeerId.Remove(changedUser.m_SteamID);
                    _peerIdToSteam.Remove(peerId);
                    try { SteamNetworking.CloseP2PSessionWithUser(changedUser); } catch { }
                    OnPeerDisconnected?.Invoke(peerId, "Left Steam Lobby");
                }
            }
        }

        private void OnP2PSessionRequest(P2PSessionRequest_t param)
        {
            if (!_isRunning || !_currentLobbyId.IsValid()) return;

            CSteamID requester = param.m_steamIDRemote;
            if ((_isHost || requester == _hostSteamId) && IsMemberOfCurrentLobby(requester))
            {
                SteamNetworking.AcceptP2PSessionWithUser(requester);
                EnsurePeerRegistered(requester);
                _log.Info($"SteamP2PTransport: Accepted P2P session with lobby member {requester.m_SteamID}.");
            }
        }

        private void OnP2PSessionConnectFail(P2PSessionConnectFail_t param)
        {
            CSteamID failedUser = param.m_steamIDRemote;
            if (_steamToPeerId.TryGetValue(failedUser.m_SteamID, out int peerId))
            {
                _steamToPeerId.Remove(failedUser.m_SteamID);
                _peerIdToSteam.Remove(peerId);
                OnPeerDisconnected?.Invoke(peerId, $"Steam P2P error {(EP2PSessionError)param.m_eP2PSessionError}");
            }
        }

        private bool IsMemberOfCurrentLobby(CSteamID user)
        {
            int count = SteamMatchmaking.GetNumLobbyMembers(_currentLobbyId);
            for (int i = 0; i < count; i++)
            {
                if (SteamMatchmaking.GetLobbyMemberByIndex(_currentLobbyId, i) == user)
                {
                    return true;
                }
            }
            return false;
        }

        private int EnsurePeerRegistered(CSteamID steamId)
        {
            if (_steamToPeerId.TryGetValue(steamId.m_SteamID, out int existing))
            {
                return existing;
            }

            int id = _nextPeerId++;
            _steamToPeerId[steamId.m_SteamID] = id;
            _peerIdToSteam[id] = steamId;
            return id;
        }

        private static EP2PSend ToSteamSend(DeliveryMode mode)
        {
            switch (mode)
            {
                case DeliveryMode.ReliableOrdered:
                    return EP2PSend.k_EP2PSendReliable;
                case DeliveryMode.ReliableUnordered:
                    return EP2PSend.k_EP2PSendReliableWithBuffering;
                case DeliveryMode.UnreliableSequenced:
                    return EP2PSend.k_EP2PSendUnreliableNoDelay;
                default:
                    return EP2PSend.k_EP2PSendReliable;
            }
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
