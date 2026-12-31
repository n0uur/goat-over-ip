using System.Collections.Generic;
using GoatOverIP.Core.Net;

namespace GoatOverIP.Core.Session
{
    public enum SessionRole : byte
    {
        None = 0,
        Host = 1,
        Client = 2
    }

    public enum ConnectionPhase : byte
    {
        Disconnected = 0,
        Connecting = 1,
        Handshaking = 2,
        TransferringSnapshot = 3,
        LoadingWorld = 4,
        InGame = 5
    }

    public sealed class RemotePlayerInfo
    {
        public bool OwnsWoolhaven = true;
        public byte PlayerId;
        public int PeerId;
        public string Name;
        public bool IsLamb;
        public string SceneName = string.Empty;
        public int Location;
        public bool IsPaused;
        public bool IsInLocalMenu;
        public PlayerStatePacket LastState;
        public bool HasState;
        public double LastStateReceivedAt;
    }

    public sealed class SessionState
    {
        public SessionRole Role { get; set; } = SessionRole.None;
        public ConnectionPhase Phase { get; set; } = ConnectionPhase.Disconnected;
        public byte LocalPlayerId { get; set; } = ProtocolConstants.HostPlayerId;
        public string LocalPlayerName { get; set; } = "Lamb";
        public int HostPeerId { get; set; } = -1;
        public bool WorldFrozenByPause { get; set; }
        public byte PausedMask { get; set; }
        public string StatusMessage { get; set; } = "Offline";

        public bool IsActive => Role != SessionRole.None && Phase != ConnectionPhase.Disconnected;
        public bool IsHost => Role == SessionRole.Host;
        public bool IsClient => Role == SessionRole.Client;
        public bool LocalIsLamb => LocalPlayerId == ProtocolConstants.HostPlayerId;

        private readonly Dictionary<byte, RemotePlayerInfo> _remotePlayers = new Dictionary<byte, RemotePlayerInfo>();
        private readonly Dictionary<int, byte> _peerToPlayerId = new Dictionary<int, byte>();

        public IReadOnlyDictionary<byte, RemotePlayerInfo> RemotePlayers => _remotePlayers;
        public bool HasRemotePlayers => _remotePlayers.Count > 0;

        public void AddOrUpdateRemote(RemotePlayerInfo info)
        {
            _remotePlayers[info.PlayerId] = info;
            if (info.PeerId >= 0)
            {
                _peerToPlayerId[info.PeerId] = info.PlayerId;
            }
        }

        public bool TryGetRemoteByPeer(int peerId, out RemotePlayerInfo info)
        {
            if (_peerToPlayerId.TryGetValue(peerId, out byte playerId) && _remotePlayers.TryGetValue(playerId, out info))
            {
                return true;
            }
            info = null;
            return false;
        }

        public bool TryGetRemoteById(byte playerId, out RemotePlayerInfo info)
        {
            return _remotePlayers.TryGetValue(playerId, out info);
        }

        public RemotePlayerInfo GetPrimaryRemote()
        {
            foreach (RemotePlayerInfo info in _remotePlayers.Values)
            {
                return info;
            }
            return null;
        }

        public bool RemoveByPeer(int peerId, out RemotePlayerInfo removed)
        {
            if (_peerToPlayerId.TryGetValue(peerId, out byte playerId))
            {
                _peerToPlayerId.Remove(peerId);
                if (_remotePlayers.TryGetValue(playerId, out removed))
                {
                    _remotePlayers.Remove(playerId);
                    return true;
                }
            }
            removed = null;
            return false;
        }

        public void Reset()
        {
            Role = SessionRole.None;
            Phase = ConnectionPhase.Disconnected;
            LocalPlayerId = ProtocolConstants.HostPlayerId;
            HostPeerId = -1;
            WorldFrozenByPause = false;
            PausedMask = 0;
            StatusMessage = "Offline";
            _remotePlayers.Clear();
            _peerToPlayerId.Clear();
        }
    }
}
