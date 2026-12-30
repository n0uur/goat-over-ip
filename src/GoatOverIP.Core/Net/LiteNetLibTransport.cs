using System;
using System.Collections.Generic;
using LiteNetLib;

namespace GoatOverIP.Core.Net
{
    public sealed class LiteNetLibTransport : INetworkTransport
    {
        private readonly EventBasedNetListener _listener;
        private readonly NetManager _netManager;
        private readonly Dictionary<int, NetPeer> _peers = new Dictionary<int, NetPeer>();
        private int _maxClients = 1;
        private bool _isHost;

        public bool IsRunning => _netManager.IsRunning;
        public bool IsHost => _isHost;
        public int ConnectedPeerCount => _peers.Count;

        public event Action<int> OnPeerConnected;
        public event Action<int, string> OnPeerDisconnected;
        public event Action<int, byte[], int> OnPacketReceived;

        public LiteNetLibTransport()
        {
            _listener = new EventBasedNetListener();
            _netManager = new NetManager(_listener)
            {
                AutoRecycle = true,
                DisconnectTimeout = 20000,
                PingInterval = 1000,
                UpdateTime = 10,
                UnsyncedEvents = false,
                ChannelsCount = 4
            };

            _listener.ConnectionRequestEvent += request =>
            {
                if (!_isHost)
                {
                    request.Reject();
                    return;
                }

                if (_peers.Count >= _maxClients)
                {
                    request.Reject();
                    return;
                }

                request.AcceptIfKey(ProtocolConstants.ConnectionKey);
            };

            _listener.PeerConnectedEvent += peer =>
            {
                _peers[peer.Id] = peer;
                OnPeerConnected?.Invoke(peer.Id);
            };

            _listener.PeerDisconnectedEvent += (peer, disconnectInfo) =>
            {
                _peers.Remove(peer.Id);
                OnPeerDisconnected?.Invoke(peer.Id, disconnectInfo.Reason.ToString());
            };

            _listener.NetworkReceiveEvent += (peer, reader, channel, deliveryMethod) =>
            {
                int len = reader.AvailableBytes;
                if (len <= 0)
                {
                    return;
                }

                byte[] payload = new byte[len];
                reader.GetBytes(payload, len);
                OnPacketReceived?.Invoke(peer.Id, payload, len);
            };
        }

        public bool StartHost(int port, int maxClients = 1)
        {
            Stop();
            _isHost = true;
            _maxClients = Math.Max(1, maxClients);
            return _netManager.Start(port);
        }

        public bool StartClient(string address, int port)
        {
            Stop();
            _isHost = false;
            if (!_netManager.Start())
            {
                return false;
            }

            NetPeer peer = _netManager.Connect(address, port, ProtocolConstants.ConnectionKey);
            return peer != null;
        }

        public void Stop()
        {
            if (_netManager.IsRunning)
            {
                _netManager.Stop();
            }
            _peers.Clear();
            _isHost = false;
        }

        public void Poll()
        {
            if (_netManager.IsRunning)
            {
                _netManager.PollEvents();
            }
        }

        public void Send(int peerId, byte[] data, int length, DeliveryMode mode)
        {
            if (!_netManager.IsRunning || data == null || length <= 0)
            {
                return;
            }

            if (_peers.TryGetValue(peerId, out NetPeer peer) && peer.ConnectionState == ConnectionState.Connected)
            {
                peer.Send(data, 0, length, ToLiteNetDelivery(mode));
            }
        }

        public void Broadcast(byte[] data, int length, DeliveryMode mode, int excludePeerId = -1)
        {
            if (!_netManager.IsRunning || data == null || length <= 0)
            {
                return;
            }

            DeliveryMethod method = ToLiteNetDelivery(mode);
            foreach (KeyValuePair<int, NetPeer> kvp in _peers)
            {
                if (kvp.Key == excludePeerId)
                {
                    continue;
                }

                if (kvp.Value.ConnectionState == ConnectionState.Connected)
                {
                    kvp.Value.Send(data, 0, length, method);
                }
            }
        }

        public int GetPingMs(int peerId)
        {
            if (_peers.TryGetValue(peerId, out NetPeer peer))
            {
                return peer.Ping;
            }

            foreach (NetPeer p in _peers.Values)
            {
                return p.Ping;
            }

            return -1;
        }

        private static DeliveryMethod ToLiteNetDelivery(DeliveryMode mode)
        {
            switch (mode)
            {
                case DeliveryMode.ReliableOrdered:
                    return DeliveryMethod.ReliableOrdered;
                case DeliveryMode.ReliableUnordered:
                    return DeliveryMethod.ReliableUnordered;
                case DeliveryMode.UnreliableSequenced:
                    return DeliveryMethod.Sequenced;
                default:
                    return DeliveryMethod.ReliableOrdered;
            }
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
